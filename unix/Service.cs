using System;
using System.IO;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Runtime.InteropServices;
using System.Collections.Concurrent;

namespace Coroxy;

sealed class Proxy:IDisposable {
    readonly int fixture;
    readonly Collector sink;
    readonly Stats store;
    readonly ConcurrentQueue<string> lines=new();
    Process child;
    long launched,retry;
    int overflow;
    public bool Ready{get;private set;}
    public int Port{get;private set;}
    public int Pid=>child?.Id??0;
    public Proxy(Stats store,Collector sink,int fixture=0){
        this.store=store;this.sink=sink;this.fixture=fixture;
    }
    public static ProcessStartInfo Command(params string[] args){
        var p=Platform.ProcessInfo(Platform.Mitm,args);p.WorkingDirectory=Platform.Resources;
        p.Environment.Clear();p.Environment["HOME"]=Platform.Home;p.Environment["PATH"]="/usr/bin:/bin:/usr/sbin:/sbin";
        p.Environment["PYTHONDONTWRITEBYTECODE"]="1";p.Environment["LANG"]="en_US.UTF-8";
        if(Platform.Mac&&Environment.GetEnvironmentVariable("TMPDIR") is string tmp)p.Environment["TMPDIR"]=tmp;
        return p;
    }
    public static void Prepare(){
        Platform.Private(Platform.Folder);Platform.Private(Platform.Proxy);
        foreach(var f in Directory.EnumerateFileSystemEntries(Platform.Proxy)){
            if(new FileInfo(f).LinkTarget!=null||Path.GetFileName(f) is "config.yaml" or "config.yml")throw new IOException("Unexpected proxy configuration");
        }
        if(!File.Exists(Platform.Cert)||!File.Exists(Path.Combine(Platform.Proxy,"mitmproxy-ca.pem"))){
            if(Platform.Run(Command("--set","confdir="+Platform.Proxy,"--options"),45000)!=0||!File.Exists(Platform.Cert))
                throw new IOException("인증서를 초기화할 수 없습니다.");
        }
    }
    void Start(){
        Port=fixture!=0?0:Platform.ProxyPort;
        var p=Command("--mode","regular@127.0.0.1:"+Port,
          "--set","confdir="+Platform.Proxy,"--set","connection_strategy=lazy","--set","ssl_insecure=false",
          "--set","flow_detail=0","--set","store_streamed_bodies=false","--set","termlog_verbosity=error",
          "-s",Path.Combine(Platform.Resources,"monitor/relay.py"));
        p.ArgumentList.Add("--allow-hosts");
        p.ArgumentList.Add(fixture==0?@"^(?i:chatgpt\.com|www\.chatgpt\.com|chat\.openai\.com):443$":@"^127\.0\.0\.1:"+fixture+"$");
        p.Environment["COROXY_KEY"]=Stats.Hex(store.Key);
        p.Environment["COROXY_RUNNER"]=Environment.ProcessId.ToString();
        p.Environment["COROXY_LISTEN"]=Port.ToString();p.Environment["COROXY_CLIENTS"]=Platform.Clients();
        if(fixture!=0)p.Environment["COROXY_FIXTURE"]=fixture.ToString();
        p.RedirectStandardOutput=p.RedirectStandardError=true;
        child=new Process{StartInfo=p};
        child.OutputDataReceived+=(_,e)=>{
            if(e.Data is not string line||line.Length>2048||!line.StartsWith("COROXY ",StringComparison.Ordinal))return;
            if(lines.Count>8192){Interlocked.Increment(ref overflow);return;}lines.Enqueue(line[7..]);
        };
        child.ErrorDataReceived+=(_,e)=>{if(e.Data?.Contains("Error:")==true)Interlocked.Increment(ref overflow);};
        child.Start();launched=Stats.Time();child.BeginOutputReadLine();child.BeginErrorReadLine();
    }
    public void Tick(){
        if(Interlocked.Exchange(ref overflow,0)>0)sink.Count("gap");
        try{
            if(child==null){if(Stats.Time()<retry)return;Start();}
            for(int n=0;n<512&&lines.TryDequeue(out var data);n++){
                Row e;try{e=Row.Parse(data);}catch{sink.Count("malformed");continue;}
                if(e.S("type")=="ready"){
                    if(fixture!=0)Port=(int)e.N("port").Value;
                    if(e.N("port")!=Port||Port<1024)throw new IOException("port mismatch");
                    Ready=true;store.Health("regularError","");continue;
                }
                try{sink.Feed(e);}catch{sink.Count("malformed");}
            }
            if(child.HasExited||(!Ready&&Stats.Time()-launched>40000))throw new IOException("mitmdump startup");
        }catch(Exception ex){
            store.Health("regularError",ex.GetType().Name);Dispose();retry=Stats.Time()+5000;
            if(fixture!=0)throw;
        }
    }
    public void Dispose(){
        Ready=false;
        if(child!=null){
            try{if(!child.HasExited)child.Kill(true);child.WaitForExit(3000);}catch{}
            child.Dispose();child=null;
        }
    }
}

static class UnixService {
    public static int Run(bool service){
        Platform.Private(Platform.Folder);
        foreach(var n in new[]{"agent.lock","coroxy.sqlite","coroxy.sqlite-wal","coroxy.sqlite-shm","identity.bin"})
            if(new FileInfo(Path.Combine(Platform.Folder,n)).LinkTarget!=null)throw new IOException("Unexpected link");
        FileStream lease;
        try{lease=File.Open(Path.Combine(Platform.Folder,"agent.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
        catch(IOException){return 0;}
        using var held=lease;
        using var stop=new ManualResetEvent(false);
        using var term=PosixSignalRegistration.Create(PosixSignal.SIGTERM,e=>{e.Cancel=true;stop.Set();});
        using var intr=PosixSignalRegistration.Create(PosixSignal.SIGINT,e=>{e.Cancel=true;stop.Set();});
        Proxy.Prepare();
        using var s=new Stats(Platform.Db,Stats.Identity(Platform.Folder));
        var history=new History(s,Platform.Codex);var sink=new Collector(s);
        using var proxy=new Proxy(s,sink);
        var path=Path.Combine(Platform.Folder,"health.json");
        string mode=service?(Platform.Mac?"launchd":"systemd"):"user";
        long scan=0,beat=0,prune=0;
        void Update(bool up){
            long now=up?Stats.Time():0;
            s.Db.Transaction(()=>{
                s.Health("beat",now);s.Health("revision",s.Revision);s.Health("version","2.2.3");s.Health("mode",mode);
                s.Health("regular",up&&proxy.Ready?"ready":"offline");
            });
            Platform.Write(path,JsonSerializer.Serialize(new{pid=Environment.ProcessId,mode,beat=now,regular=up&&proxy.Ready}));
        }
        Update(true);
        try{
            while(!stop.WaitOne(80)){
                long now=Stats.Time();
                proxy.Tick();
                if(Math.Abs(now-scan)>900){history.Tick();scan=now;}
                if(Math.Abs(now-prune)>60000){s.Prune();prune=now;}
                if(Math.Abs(now-beat)>800){Update(true);beat=now;}
            }
        }finally{Update(false);}
        return 0;
    }
}
