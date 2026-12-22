using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using Forms=System.Windows.Forms;

namespace Coroxy {
  static class TrayTests {
    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hwnd,int msg,IntPtr wp,IntPtr lp);
    static string next;
    static int prompts;
    static void Require(bool ok,string description){
      if(!ok)throw new Exception(description);
      Console.WriteLine("PASS "+description);
    }
    static Window Dashboard(){
      using(var xaml=Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml")){
        var w=(Window)XamlReader.Load(xaml);
        w.ShowInTaskbar=false;w.ShowActivated=false;w.Opacity=0;
        w.WindowStartupLocation=WindowStartupLocation.Manual;w.Left=-8000;w.Top=-8000;
        return w;
      }
    }
    static void OnLoaded(object sender,RoutedEventArgs e){
      var dialog=sender as Window;
      if(dialog==null||dialog.Owner==null)return;
      dialog.Opacity=0;prompts++;
      var panel=(StackPanel)dialog.Content;
      var actions=(StackPanel)panel.Children[2];
      foreach(Button button in actions.Children){
        if((string)button.Content!=next)continue;
        next=null;
        dialog.Dispatcher.BeginInvoke(new Action(delegate{button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}));
        return;
      }
      dialog.Close();
    }
    static async Task Choose(string label,Action act){
      int before=prompts;
      next=label;act();
      for(int i=0;i<60&&next!=null;i++)await Task.Delay(25);
      await Task.Delay(90);
      Require(next==null&&prompts==before+1,"single prompt: "+label);
    }
    static async Task Check(){
      var window=Dashboard();
      using(var tray=new MonitorTray(window,false)){
        window.Show();await Task.Delay(100);
        var hwnd=new WindowInteropHelper(window).Handle;
        Action minimize=delegate{SendMessage(hwnd,0x0112,(IntPtr)0xf020,IntPtr.Zero);};
        await Choose("취소",window.Close);
        Require(window.IsVisible&&window.WindowState==WindowState.Normal,"cancel close");
        await Choose("일반 최소화",minimize);
        Require(window.IsVisible&&window.WindowState==WindowState.Minimized,"normal minimize");
        window.WindowState=WindowState.Normal;
        await Choose("취소",delegate{window.WindowState=WindowState.Minimized;});
        Require(window.WindowState==WindowState.Normal,"cancel minimize");
        await Choose("트레이로 보내기",minimize);
        var icon=(Forms.NotifyIcon)typeof(MonitorTray).GetField("icon",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(tray);
        Require(!window.IsVisible&&icon.Visible,"minimize to tray");
        icon.ContextMenuStrip.Items[0].PerformClick();
        Require(window.IsVisible&&!icon.Visible,"open from tray");
        await Choose("트레이로 보내기",window.Close);
        Require(!window.IsVisible&&icon.Visible&&MonitorTray.Wake(),"close to tray and shortcut signal");
        for(int i=0;i<60&&!window.IsVisible;i++)await Task.Delay(25);
        Require(window.IsVisible&&!icon.Visible,"shortcut restored window");
        await Choose("트레이로 보내기",window.Close);
        int count=prompts;
        icon.ContextMenuStrip.Items[2].PerformClick();
        await Task.Delay(100);
        Require(!window.IsLoaded&&count==prompts,"quit without another prompt");
      }
      Require(!MonitorTray.Wake(),"release shortcut event");
      var probe=Dashboard();
      using(var tray=new MonitorTray(probe,true)){
        probe.Show();
        await Choose("프로브 창 종료",probe.Close);
        Require(!probe.IsLoaded,"close probe");
      }
      var normal=Dashboard();
      using(var tray=new MonitorTray(normal,false)){
        normal.Show();
        await Choose("모니터 종료",normal.Close);
        Require(!normal.IsLoaded,"close monitor");
      }
      var hidden=Dashboard();
      using(var tray=new MonitorTray(hidden,false)){
        hidden.Show();
        await Choose("트레이로 보내기",hidden.Close);
        int count=prompts;
        using(var proc=Process.GetCurrentProcess())
        using(var ev=EventWaitHandle.OpenExisting(@"Local\Coroxy.Monitor.Update."+proc.Id))ev.Set();
        for(int i=0;i<60&&hidden.IsLoaded;i++)await Task.Delay(25);
        Require(!hidden.IsLoaded&&count==prompts,"update while hidden");
      }
    }
    [STAThread] public static int Main(){
      Console.OutputEncoding=new System.Text.UTF8Encoding(false);
      var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
      EventManager.RegisterClassHandler(typeof(Window),FrameworkElement.LoadedEvent,new RoutedEventHandler(OnLoaded));
      app.Dispatcher.BeginInvoke(new Action(async delegate{
        try{await Check();app.Shutdown(0);}
        catch(Exception ex){Console.Error.WriteLine(ex);app.Shutdown(1);}
      }));
      return app.Run();
    }
  }
}
