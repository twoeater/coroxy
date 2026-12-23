using System;
using System.IO;

namespace Coroxy {
  // Closing a dialog without selecting a button always means Cancel.
  enum TrayChoice { Cancel, Default, Hide, Ask }

  sealed class TrayPreferences {
    readonly string path;
    public readonly bool Probe;
    public TrayChoice Minimize{get;private set;}
    public TrayChoice Close{get;private set;}

    public TrayPreferences(bool probe,string folder=null){
      Probe=probe;
#if COROXY_UNIX
      folder=folder??Platform.Folder;
#else
      folder=folder??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Coroxy");
#endif
      path=Path.Combine(folder,probe?"probe-window.ini":"window.ini");
      Reload();
    }
    static TrayChoice Parse(string value){
      return value=="Hide"?TrayChoice.Hide:value=="Default"?TrayChoice.Default:TrayChoice.Ask;
    }
    // Read when a window action is requested so other open monitors see changes.
    public void Reload(){
      Minimize=Close=TrayChoice.Ask;
      try{
        var file=new FileInfo(path);
        if(!file.Exists||file.Length>256||(file.Attributes&FileAttributes.ReparsePoint)!=0)return;
        var lines=File.ReadAllLines(path);
        if(lines.Length!=2||!lines[0].StartsWith("minimize=")||!lines[1].StartsWith("close="))return;
        Minimize=Parse(lines[0].Substring(9));Close=Parse(lines[1].Substring(6));
      }catch(IOException){}catch(UnauthorizedAccessException){}
    }
    public TrayChoice ActionFor(bool closing,bool available){
      var choice=closing?Close:Minimize;
      return choice==TrayChoice.Hide&&!available?TrayChoice.Ask:choice;
    }
    public bool Save(TrayChoice minimize,TrayChoice close){
      if(minimize==TrayChoice.Cancel||close==TrayChoice.Cancel)return false;
      string text="minimize="+minimize+"\nclose="+close+"\n";
      try{
#if COROXY_UNIX
        Platform.Write(path,text);
#else
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        if(File.Exists(path)&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return false;
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
          File.WriteAllText(temp,text);
          if(File.Exists(path))File.Replace(temp,path,null);
          else File.Move(temp,path);
        }finally{if(File.Exists(temp))File.Delete(temp);}
#endif
        Minimize=minimize;Close=close;return true;
      }catch(IOException){return false;}catch(UnauthorizedAccessException){return false;}
    }
  }

  // Closing a monitor never stops the separately running collector.
  sealed class TrayPrompt {
    public readonly string Caption,Title,Detail,DefaultLabel,HideLabel,QuitLabel,NoTrayTitle,NoTrayDetail,RememberLabel;
    public TrayPrompt(bool closing,bool probe,bool mac){
      string location=mac?"메뉴 막대":"트레이";
      QuitLabel=probe?"프로브 창 종료":"모니터 종료";
      Caption=(probe?"Coroxy 프로브":"Coroxy")+"   ·   "+(closing?"닫기":"최소화");
      Title="창을 "+location+"로 보낼까요?";
      HideLabel=location+"로 보내기";
      DefaultLabel=closing?QuitLabel:(mac?"Dock으로 최소화":"일반 최소화");
      RememberLabel=closing?"닫을 때 이 선택 기억":"최소화할 때 이 선택 기억";
      string note=probe?"창을 종료하면 메모리 집계가 끝나고 원본 로그는 남습니다.":
                        "모니터를 종료해도 실행 중인 수집기는 DB 기록을 계속합니다.";
      Detail=location+"의 Coroxy 아이콘에서 창을 다시 열 수 있습니다.\n"+note;
      NoTrayTitle=closing?"모니터를 종료할까요?":"창을 최소화할까요?";
      NoTrayDetail="이 데스크톱에서는 트레이를 사용할 수 없습니다.\n"+note;
    }
  }
}
