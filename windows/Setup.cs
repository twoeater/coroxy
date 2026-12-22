using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
[assembly:AssemblyTitle("Coroxy 설치")]
[assembly:AssemblyVersion("2.2.1.0")]
namespace Coroxy {
  sealed class Setup {
    static readonly string ps=Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe");
    static bool InstalledService(){
      using(var key=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\CoroxyMonitor"))return key!=null;
    }
    static readonly string installed=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Coroxy","App");
    static readonly string serviceHost=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Coroxy","Coroxy.Host.exe");
    static string Digest(Stream s){
      using(var sha=SHA256.Create())return Convert.ToBase64String(sha.ComputeHash(s));
    }
    static string FileDigest(string file){
      using(var stream=File.OpenRead(file))return Digest(stream);
    }
    static bool NeedsServiceUpdate(){
      if(!InstalledService())return false;
      try{
        if(File.Exists(serviceHost)&&FileDigest(Path.Combine(installed,"Coroxy.Host.exe"))==FileDigest(serviceHost))return false;
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Coroxy.zip"))
        using(var zip=new ZipArchive(stream,ZipArchiveMode.Read)){
          foreach(var e in zip.Entries){
            var path=Path.Combine(installed,e.FullName);
            if(!File.Exists(path)||(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0||new FileInfo(path).Length!=e.Length)return false;
            using(var input=e.Open())if(Digest(input)!=FileDigest(path))return false;
          }
        }
        return true;
      }catch{return false;}
    }
    static int FinishService(){
      try{
        var file=Path.Combine(installed,"Register-Service.ps1");
        var start=new ProcessStartInfo(ps,"-NoLogo -NoProfile -NonInteractive -File \""+file+"\""){
          WorkingDirectory=installed,UseShellExecute=false,CreateNoWindow=true};
        start.EnvironmentVariables["PSModulePath"]=Path.Combine(Path.GetDirectoryName(ps),"Modules");
        using(var p=Process.Start(start)){
          p.WaitForExit();
          return p.ExitCode==0&&InstalledService()&&FileDigest(serviceHost)==FileDigest(Path.Combine(installed,"Coroxy.Host.exe"))?0:12;
        }
      }catch{return 12;}
    }
    static int Execute(bool verify,bool service){
      string dir=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"CoroxySetup-"+Guid.NewGuid().ToString("N")));
      var paths=new List<string>();
      var folders=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      if(Directory.Exists(dir))throw new IOException();
      Directory.CreateDirectory(dir);
      try{
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Coroxy.zip"))
        using(var zip=new ZipArchive(stream,ZipArchiveMode.Read)){
          long total=0;
          foreach(var e in zip.Entries){
            string name=e.FullName.Replace('/','\\');
            string path=Path.GetFullPath(Path.Combine(dir,name));
            if(!path.StartsWith(dir+"\\",StringComparison.OrdinalIgnoreCase)||name.Contains(":")||name.Contains("..")||
              Path.IsPathRooted(name)||(total+=e.Length)>150000000)throw new InvalidDataException();
            string folder=Path.GetDirectoryName(path);
            Directory.CreateDirectory(folder);
            for(string p=folder;p!=dir;p=Path.GetDirectoryName(p))folders.Add(p);
            using(var target=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
              paths.Add(path);
              using(var source=e.Open())source.CopyTo(target);
            }
          }
        }
        var start=new ProcessStartInfo(ps,"-NoLogo -NoProfile -NonInteractive -File \""+Path.Combine(dir,"Install.ps1")+"\""+
          (verify?" -Preflight":service?" -Service":""));
        start.WorkingDirectory=dir;start.UseShellExecute=false;start.CreateNoWindow=true;
        start.RedirectStandardOutput=true;start.RedirectStandardError=true;
        start.EnvironmentVariables["PSModulePath"]=Path.Combine(Path.GetDirectoryName(ps),"Modules");
        using(var p=Process.Start(start)){
          var errors=p.StandardError.ReadToEndAsync();
          var output=p.StandardOutput.ReadToEndAsync();
          p.WaitForExit();
          if(p.ExitCode==0&&output.Result.Contains(verify?"Verified offline package.":"Coroxy 2.2.1 installation ready."))return 0;
          if(p.ExitCode==12||output.Result.Contains("COROXY_SERVICE_PENDING"))return 12;
          string error=errors.Result;
          if(error.Contains("COROXY_BUSY"))return 8;
          if(error.Contains("Certificate registration cancelled"))return 9;
          if(error.Contains("COROXY_START_FAILED"))return 10;
          if(error.Contains("No desktop package"))return 11;
          if(error.Contains("Start setup as a normal"))return 13;
          if(error.Contains("Invalid app signature"))return 14;
          if(error.Contains("PSSecurityException"))return 15;
          if(error.Contains("Certificate")||error.Contains("trust"))return 16;
          return 5;
        }
      }finally{
        // Only our newly created files, no recursive cleanup of unknown paths.
        foreach(var path in paths)try{File.Delete(path);}catch{}
        var ordered=new List<string>(folders);ordered.Sort((a,b)=>b.Length.CompareTo(a.Length));
        foreach(var folder in ordered)try{Directory.Delete(folder,false);}catch{}
        try{Directory.Delete(dir,false);}catch{}
      }
    }
    static int Run(bool verify,bool service){
      try{return Execute(verify,service);}catch(Exception){return 4;}
    }
    static string Message(int code,bool service){
      switch(code){
        case 0:return "설치를 마쳤습니다. HTTP 프록시가 127.0.0.1:18765에서 실행 중입니다."+(service?" Windows 서비스는 다음 로그인부터 실행됩니다.":"");
        case 8:return "프록시가 사용 중입니다. 응답이 끝나고 12초 뒤에 다시 시도하세요.";
        case 9:return "인증서 등록을 취소했습니다. 설치가 중단되었습니다.";
        case 10:return "수집기 기동을 확인하지 못했습니다. 로컬 포트 18765와 Windows 인증서를 확인하세요.";
        case 11:return "Windows용 ChatGPT 앱을 먼저 설치하세요.";
        case 12:return "현재 로그인에서는 실행 중입니다. Windows 서비스 등록만 남았습니다. 다시 시도한 뒤 관리자 동의 창에서 확인하세요.";
        case 13:return "일반 사용자로 설치 파일을 여세요. 서비스 등록 시에만 관리자 권한이 필요합니다.";
        case 14:return "ChatGPT 앱 서명을 확인하지 못했습니다.";
        case 15:return "Windows 정책으로 설치 스크립트를 실행할 수 없습니다.";
        case 16:return "현재 계정의 프록시 인증서를 확인하지 못했습니다.";
        default:return "설치를 완료하지 못했습니다. 설치 경로와 Windows 구성 요소를 확인하세요.  ("+code+")";
      }
    }
    static Brush Color(string hex){return (Brush)new BrushConverter().ConvertFromString(hex);}
    static TextBlock Label(string t,int size,string color,int below){
      return new TextBlock{Text=t,FontSize=size,Foreground=Color(color),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,below)};
    }
    [STAThread] static int Main(string[] args){
      if(args.Length==1&&args[0]=="--verify")return Run(true,false);
      if(args.Length==1&&args[0]=="--check-service-update")return NeedsServiceUpdate()?12:0;
      if(args.Length==1&&args[0]=="--upgrade"){
        string app=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Coroxy","App","Coroxy.Host.exe");
        if(!File.Exists(app))return 2;
        return NeedsServiceUpdate()?FinishService():Run(false,InstalledService());
      }
      if(args.Length>0)return 2;
      var appUI=new Application();
      var w=new Window{Title="Coroxy 설치",WindowStartupLocation=WindowStartupLocation.CenterScreen,Width=530,
        SizeToContent=SizeToContent.Height,ResizeMode=ResizeMode.NoResize,Background=Brushes.White,FontFamily=new FontFamily("Malgun Gothic")};
      var content=new StackPanel();w.Content=content;
      var top=new StackPanel{Background=Color("#122439")};
      var brand=Label("COROXY    /    2.2.1",14,"#69E1C4",0);brand.FontWeight=FontWeights.Bold;brand.Margin=new Thickness(26,22,0,5);
      var title=Label("응답 모니터 설치",24,"#FFFFFF",0);title.FontWeight=FontWeights.Bold;title.Margin=new Thickness(25,0,0,22);
      top.Children.Add(brand);top.Children.Add(title);content.Children.Add(top);
      var panel=new StackPanel{Margin=new Thickness(26,20,26,22)};content.Children.Add(panel);
      panel.Children.Add(Label("현재 계정에 C# 수집기와 mitmproxy를 함께 설치합니다. 기존 대화 통계와 연결 설정은 유지합니다.",14,"#19374E",16));
      bool registered=InstalledService(),repair=NeedsServiceUpdate();
      var check=new CheckBox{Content=registered?"기존 Windows 서비스 업데이트":"로그인 시 Windows 서비스 자동 실행",IsChecked=true,IsEnabled=!registered,FontSize=14,FontWeight=FontWeights.SemiBold};
      panel.Children.Add(check);
      var note=Label("서비스 설치에는 관리자 동의가 필요합니다. 새 인증서가 필요하면 현재 계정의 신뢰 등록 여부를 별도로 묻습니다.",12,"#4B6279",15);
      note.Margin=new Thickness(0,7,0,16);panel.Children.Add(note);
      var status=Label("진행 중인 프록시 요청이 있으면 설치를 보류합니다.",13,"#086E62",13);
      panel.Children.Add(status);
      var bar=new ProgressBar{Height=4,Foreground=Color("#00856E"),Visibility=Visibility.Collapsed,Margin=new Thickness(0,0,0,12)};panel.Children.Add(bar);
      var button=new Button{Content="설치 시작",Height=40,Background=Color("#106E65"),BorderThickness=new Thickness(0),Foreground=Brushes.White,FontSize=14,FontWeight=FontWeights.SemiBold};
      if(repair){
        title.Text="서비스 업데이트 마무리";
        button.Content="서비스 업데이트";
        status.Text="Coroxy 2.2.1이 설치되어 있습니다. 실행 중인 수집기는 그대로 유지됩니다.";
      }
      panel.Children.Add(button);
      bool busy=false,done=false;
      w.Closing+=(o,e)=>e.Cancel=busy;
      button.Click+=async delegate{
        if(done){w.Close();return;}
        bool service=check.IsChecked==true;
        busy=true;button.IsEnabled=false;check.IsEnabled=false;
        bar.Visibility=Visibility.Visible;bar.IsIndeterminate=true;
        status.Text=repair?"Windows 관리자 동의 창에서 서비스 업데이트를 승인하세요.":"패키지를 검사하고 있습니다. Windows 확인 창이 뜨면 내용을 확인하세요.";
        int code=await Task.Run(()=>repair?FinishService():Run(false,service));
        busy=false;done=code==0;
        if(code==12){repair=true;check.IsChecked=true;}
        bar.Visibility=Visibility.Collapsed;button.IsEnabled=true;
        status.Foreground=Color(code==0?"#086E62":"#A64713");
        status.Text=repair&&done?"서비스 등록을 확인했습니다. 다음 로그인부터 C# 수집기가 자동 실행됩니다.":Message(code,service);
        check.IsEnabled=!repair&&!registered&&!done;button.Content=done?"닫기":repair?"서비스 등록 다시 시도":"다시 시도";
      };
      return appUI.Run(w);
    }
  }
}
