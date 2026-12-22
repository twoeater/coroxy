using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace Coroxy {
  static class Agent {
    public static bool Idle(){
      var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Coroxy","Data","coroxy.sqlite");
      if(!File.Exists(path))return true;
      using(var db=new Sql(path,true)){
        long last=db.One("SELECT max(cast(v AS integer)) t FROM health WHERE k IN ('chatLast','callLast')").N("t")??0;
        return Stats.Time()-last>12000&&db.One("SELECT count(*) n FROM events WHERE state='live' AND wire=1").N("n")==0;
      }
    }
    static void Beat(Stats s,string path,Row status,Relay relay){
      long now=s.Now();status["beat"]=now;
      if(relay.Ready)status["regular"]=relay.Pid;
      else status.Remove("regular");
      s.Db.Transaction(delegate{
        s.Health("mode",status["mode"]);s.Health("runtime","C#");s.Health("version","2.2.3");
        s.Health("regular",relay.Ready?"ready":"offline");
        s.Health("beat",now);s.Health("revision",s.Revision);
      });
      var tmp=path+".new";
      File.WriteAllText(tmp,Row.Json().Serialize(status),new UTF8Encoding(false));
      if(File.Exists(path))File.Replace(tmp,path,null);else File.Move(tmp,path);
    }
    public static void Run(string root,string folder,bool service,ManualResetEvent stop){
      string file=Path.Combine(folder,"coroxy.sqlite");
      foreach(var f in new[]{file,file+"-wal",file+"-shm",Path.Combine(folder,"health.json"),Path.Combine(folder,"health.json.new")})
        if(File.Exists(f)&&(File.GetAttributes(f)&FileAttributes.ReparsePoint)!=0)throw new IOException("Unexpected link");
      using(var s=new Stats(file,Stats.Identity(folder))){
        var history=new History(s,Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex"));
        var sink=new Collector(s);
        using(var relay=new Relay(root,s,sink)){
          var path=Path.Combine(folder,"health.json");var flag=Path.Combine(folder,"stop-agent");
          int pid;using(var me=Process.GetCurrentProcess())pid=me.Id;
          var status=Row.Of("pid",pid,"mode",service?"service":"user","runtime","C#");
          long check=0,lastBeat=0,lastScan=0;
          s.Health("boot",s.Now());Beat(s,path,status,relay);
          Row cfg=null;
          while(!stop.WaitOne(0)){
            try{
              long now=s.Now();
              if(!service&&File.Exists(flag)&&File.ReadAllText(flag).Trim()==pid.ToString())break;
              if(now-check>=60000||now<check){
                s.Prune();check=now;
                if(cfg==null){
                  try{cfg=Launch.Verify(root);s.Health("prerequisites","ok");}
                  catch{s.Health("prerequisites","missing");}
                }
              }
              relay.Tick(cfg);
              if(now-lastScan>=900||now<lastScan){history.Tick();lastScan=now;}
              if(now-lastBeat>=800||now<lastBeat){Beat(s,path,status,relay);lastBeat=now;}
            }catch{try{s.Health("agentError","collection");}catch{}}
            stop.WaitOne(90);
          }
          s.Health("regular","offline");s.Health("beat",0);
        }
      }
    }
  }
}
