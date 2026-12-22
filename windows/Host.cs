using System;
using System.IO;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;

namespace Coroxy {
  // The service template runs under the signing-in user. Refuse SYSTEM, other
  // accounts, and elevated tokens even when someone starts the host manually.
  sealed class Host : ServiceBase {
    readonly ManualResetEvent stop = new ManualResetEvent(false);
    readonly bool asService;
    readonly string sid;
    readonly string root;
    Thread worker;
    Host(bool service, string account) {
      sid=account; asService=service; ServiceName="CoroxyMonitor";
      AutoLog=false; CanStop=true; CanShutdown=true;
      root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Coroxy","App");
    }
    static int Main(string[] args){
      try {
        if(args.Length==1&&args[0]=="--idle")return Agent.Idle()?0:8;
        string current=WindowsIdentity.GetCurrent().User.Value;
        bool scm=args.Length==2 && args[0]=="--service";
        if(!scm && (args.Length!=1 || args[0]!="--user"))return 2;
        if(scm){Run(new Host(true,args[1]));return 0;}
        return new Host(false,current).Loop();
      } catch {return 3;}
    }
    bool Allowed() {
      var id=WindowsIdentity.GetCurrent();
      return id.User.Value==sid && !id.IsSystem && !new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }
    protected override void OnStart(string[] args) {
      worker=new Thread(delegate(){try{Loop();}finally{Stop();}});
      worker.IsBackground=true;
      worker.Start();
    }
    protected override void OnStop(){stop.Set();if(worker!=null&&worker!=Thread.CurrentThread)worker.Join(12000);}
    protected override void OnShutdown(){OnStop();}
    int Loop(){
      if(!Allowed())return 4;
      string folder=Path.GetFullPath(Path.Combine(root,"..","Data"));
      Directory.CreateDirectory(folder);
      if((new DirectoryInfo(folder).Attributes&FileAttributes.ReparsePoint)!=0)return 5;
      using(var lease=new FileStream(Path.Combine(folder,"agent.lock"), FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None)){
        while(!stop.WaitOne(0)){
          try{
            Agent.Run(root,folder,asService,stop);
            return 0;
          }catch{}
          if(stop.WaitOne(3500))break;
        }
      }
      return 0;
    }
  }
}
