using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace Coroxy {
  static class Launch {
    public static ProcessStartInfo Clean(string bin,string args,string folder){
      var start=new ProcessStartInfo(bin,args){CreateNoWindow=true,UseShellExecute=false,WorkingDirectory=folder,
        RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
      start.EnvironmentVariables.Clear();
      foreach(string key in new[]{"SystemRoot","windir","SystemDrive","COMSPEC","ProgramData","ProgramFiles","ProgramFiles(x86)",
        "USERPROFILE","HOMEDRIVE","HOMEPATH","USERNAME","LOCALAPPDATA","APPDATA","TEMP","TMP","OS","PROCESSOR_ARCHITECTURE","PATHEXT"}){
        string value=Environment.GetEnvironmentVariable(key);if(value!=null)start.EnvironmentVariables[key]=value;
      }
      string ps=Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0");
      start.EnvironmentVariables["PSModulePath"]=Path.Combine(ps,"Modules");
      start.EnvironmentVariables["PATH"]=Environment.SystemDirectory+";"+ps;
      return start;
    }
    public static Row Verify(string root){
      string script=Path.Combine(root,"monitor","verify.ps1");
      string ps=Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe");
      var start=Clean(ps,"-NoLogo -NoProfile -NonInteractive -File \""+script+"\"",root);
      using(var process=Process.Start(start)){
        var output=process.StandardOutput.ReadToEndAsync();
        process.BeginErrorReadLine();
        if(!process.WaitForExit(30000)){process.Kill();throw new IOException("Prerequisite timeout");}
        if(process.ExitCode!=0)throw new IOException("Prerequisites");
        var cfg=Row.Parse(output.Result.Trim().TrimStart('\ufeff'));
        if(!String.Equals(cfg.S("mitm"),Path.Combine(root,"runtime","mitmdump.exe"),StringComparison.OrdinalIgnoreCase)
          ||String.IsNullOrEmpty(cfg.S("confdir"))||String.IsNullOrEmpty(cfg.S("sid")))throw new IOException("Bad runtime");
        return cfg;
      }
    }
  }

  sealed class Relay:IDisposable {
    readonly string root;
    readonly Stats store;
    readonly Collector collector;
    int port=18765;
    readonly ConcurrentQueue<string> lines=new ConcurrentQueue<string>();
    int count,overflow;
    long since,next;
    Process child;
    public bool Ready{get;private set;}
    public int Pid{get{return child==null?0:child.Id;}}
    public Relay(string path,Stats stats,Collector sink){
      root=path;store=stats;collector=sink;
#if COROXY_TEST
      port=0;
#endif
    }
    void Start(Row cfg){
      string args="--mode regular@127.0.0.1:"+port+" --set connection_strategy=lazy --set ssl_insecure=false"+
        " --set flow_detail=0 --set store_streamed_bodies=false --set termlog_verbosity=error"+
        " --set \"confdir="+cfg.S("confdir")+"\" -s \""+Path.Combine(root,"monitor","relay.py")+"\"";
      args+=" --allow-hosts \"^(?i:chatgpt\\.com|www\\.chatgpt\\.com|chat\\.openai\\.com):443$\"";
      var start=Launch.Clean(cfg.S("mitm"),args,root);
      var env=start.EnvironmentVariables;
      env["COROXY_KEY"]=Stats.Hex(store.Key);
      using(var me=Process.GetCurrentProcess())env["COROXY_RUNNER"]=me.Id.ToString();
      env["COROXY_LISTEN"]=port.ToString();env["COROXY_SID"]=cfg.S("sid");
      env["COROXY_EXE"]=cfg.S("exe");env["COROXY_CLI"]=cfg.S("cli");env["PYTHONDONTWRITEBYTECODE"]="1";
      child=new Process{StartInfo=start};
      child.OutputDataReceived+=delegate(object sender,DataReceivedEventArgs e){
        string line=e.Data;
        if(line==null||line.Length>2048||!line.StartsWith("COROXY ",StringComparison.Ordinal))return;
        if(Interlocked.Increment(ref count)>8192){Interlocked.Decrement(ref count);Interlocked.Increment(ref overflow);return;}
        lines.Enqueue(line.Substring(7));
      };
      child.ErrorDataReceived+=delegate(object sender,DataReceivedEventArgs e){
        if(e.Data!=null&&e.Data.Contains("Error:"))Interlocked.Increment(ref overflow);
      };
      child.Start();since=store.Now();child.BeginOutputReadLine();child.BeginErrorReadLine();
    }
    public void Tick(Row cfg){
      if(Interlocked.Exchange(ref overflow,0)>0)collector.Count("gap");
      try{
        if(child==null){
          if(cfg==null||store.Now()<next)return;
          Start(cfg);
        }
        string line;int n=0;
        while(n++<512&&lines.TryDequeue(out line)){
          Interlocked.Decrement(ref count);
          Row e;
          try{e=Row.Parse(line);}catch{collector.Count("malformed");continue;}
          if(e.S("type")=="ready"){
#if COROXY_TEST
            port=(int)e.N("port").Value;
#endif
            if(e.N("port")!=port||port<1024||port>65535)throw new IOException("Listener check");
            Ready=true;store.Health("regularError","");continue;
          }
          try{collector.Feed(e);}catch{collector.Count("malformed");}
        }
        if(child.HasExited||(!Ready&&store.Now()-since>20000))throw new IOException("Listener unavailable");
      }catch(Exception ex){
#if COROXY_TEST
        Console.WriteLine(ex.GetType().Name+" "+ex.Message+" "+(ex.InnerException==null?"":ex.InnerException.Message));
#else
        store.Health("regularFault",ex.GetType().Name);
#endif
        store.Health("regularError","failed");
        Dispose();next=store.Now()+5000;
      }
    }
    public void Dispose(){
      Ready=false;
      if(child!=null){
        try{if(!child.HasExited)child.Kill();child.WaitForExit(4000);}catch{}
        child.Dispose();child=null;
      }
    }
  }
}
