using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Forms=System.Windows.Forms;

namespace Coroxy {
  static class TrayTests {
    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hwnd,int msg,IntPtr wp,IntPtr lp);
    static string next;
    static int prompts;
    static bool remember,preview;
    static string[] options;
    static readonly string folder=Path.ChangeExtension(Assembly.GetExecutingAssembly().Location,null);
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
      var checkbox=panel.Children.OfType<CheckBox>().SingleOrDefault();
      if(checkbox!=null)checkbox.IsChecked=remember;
      var pickers=panel.Children.OfType<StackPanel>().SelectMany(x=>x.Children.OfType<ComboBox>()).ToArray();
      if(options!=null)for(int i=0;i<options.Length;i++)pickers[i].SelectedItem=options[i];
      if(preview&&((options!=null&&next=="저장"&&options[0]=="트레이로 보내기")||(remember&&next=="트레이로 보내기"))){
        panel.UpdateLayout();
        var image=new RenderTargetBitmap((int)panel.ActualWidth+48,(int)panel.ActualHeight+41,96,96,PixelFormats.Pbgra32);
        var page=new DrawingVisual();
        using(var draw=page.RenderOpen()){
          draw.DrawRectangle(Brushes.White,null,new Rect(0,0,image.PixelWidth,image.PixelHeight));
          draw.DrawRectangle(new VisualBrush(panel),null,new Rect(24,21,panel.ActualWidth,panel.ActualHeight));
        }
        image.Render(page);
        var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(image));
        using(var file=File.Create("output/Coroxy-"+(options!=null?"WindowSettings":"Remember")+".png"))enc.Save(file);
      }
      var actions=panel.Children.OfType<StackPanel>().Last();
      foreach(Button button in actions.Children){
        if((string)button.Content!=next)continue;
        next=null;
        dialog.Dispatcher.BeginInvoke(new Action(delegate{button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}));
        return;
      }
      dialog.Close();
    }
    static async Task Choose(string label,Action act,bool persist=false,params string[] settings){
      int before=prompts;
      remember=persist;options=settings.Length==0?null:settings;
      next=label;act();
      for(int i=0;i<60&&next!=null;i++)await Task.Delay(25);
      await Task.Delay(90);
      Require(next==null&&prompts==before+1,"single prompt: "+label);
    }
    static async Task Silent(Window w,Action action){
      int count=prompts;
      action();
      for(int i=0;i<60&&w.IsVisible;i++)await Task.Delay(25);
      Require(!w.IsVisible&&w.IsLoaded&&prompts==count,"automatic hide without a prompt");
      Require(MonitorTray.Wake(),"wake hidden dashboard");
      for(int i=0;i<60&&!w.IsVisible;i++)await Task.Delay(25);
      Require(w.IsVisible&&w.WindowState!=WindowState.Minimized,"restore automatically hidden window");
    }
    static Action Settings(Window w){
      return ()=>((Button)w.FindName("WindowSettings")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    static async Task CheckRestart(){
      var prefs=new TrayPreferences(false,folder);
      Require(prefs.Minimize==TrayChoice.Hide&&prefs.Close==TrayChoice.Hide,"preferences survived a process restart");
      Require(prefs.ActionFor(true,false)==TrayChoice.Ask&&prefs.ActionFor(false,false)==TrayChoice.Ask,"no tray fallback");
      Require(new TrayPreferences(true,folder).Close==TrayChoice.Ask,"probe and monitor are independent");
      var w=Dashboard();
      using(var tray=new MonitorTray(w,false,folder)){
        w.Show();await Task.Delay(80);
        Action minimize=delegate{SendMessage(new WindowInteropHelper(w).Handle,0x0112,(IntPtr)0xf020,IntPtr.Zero);};
        await Silent(w,minimize);await Silent(w,w.Close);
        await Choose("취소",Settings(w),false,"매번 묻기","매번 묻기");
        await Silent(w,w.Close);
        await Choose("저장",Settings(w),false,"매번 묻기","매번 묻기");
        await Choose("취소",w.Close,true);
        await Choose("취소",w.Close);
        await Choose("일반 최소화",minimize,true);
        w.WindowState=WindowState.Normal;
        int count=prompts;minimize();await Task.Delay(120);
        Require(w.WindowState==WindowState.Minimized&&count==prompts,"ordinary minimize remembered");
        w.WindowState=WindowState.Normal;
        await Choose("저장",Settings(w),false,"매번 묻기","모니터 종료");
        count=prompts;w.Close();await Task.Delay(120);
        Require(!w.IsLoaded&&count==prompts,"ordinary close remembered");
      }
      File.WriteAllText(Path.Combine(folder,"window.ini"),"invalid");
      prefs.Reload();
      Require(prefs.Minimize==TrayChoice.Ask&&prefs.Close==TrayChoice.Ask,"corrupt file defaults to ask");
      var bad=new TrayPreferences(false,Assembly.GetExecutingAssembly().Location);
      Require(!bad.Save(TrayChoice.Hide,TrayChoice.Hide)&&bad.Close==TrayChoice.Ask,"failed save doesn't change preferences");
    }
    static async Task Check(){
      var window=Dashboard();
      using(var tray=new MonitorTray(window,false,folder)){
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
      using(var tray=new MonitorTray(probe,true,folder)){
        probe.Show();
        await Choose("프로브 창 종료",probe.Close);
        Require(!probe.IsLoaded,"close probe");
      }
      var normal=Dashboard();
      using(var tray=new MonitorTray(normal,false,folder)){
        normal.Show();
        await Choose("모니터 종료",normal.Close);
        Require(!normal.IsLoaded,"close monitor");
      }
      var hidden=Dashboard();
      using(var tray=new MonitorTray(hidden,false,folder)){
        hidden.Show();
        await Choose("트레이로 보내기",hidden.Close,true);
        var prefs=new TrayPreferences(false,folder);
        Require(prefs.Minimize==TrayChoice.Ask&&prefs.Close==TrayChoice.Hide,"only close remembered");
        Require(MonitorTray.Wake(),"wake after remembered close");
        for(int i=0;i<60&&!hidden.IsVisible;i++)await Task.Delay(25);
        await Choose("취소",()=>hidden.WindowState=WindowState.Minimized);
        await Silent(hidden,hidden.Close);
        await Choose("저장",Settings(hidden),false,"트레이로 보내기","트레이로 보내기");
        int count=prompts;
        hidden.Close();await Task.Delay(120);
        Require(!hidden.IsVisible&&count==prompts,"saved action applies immediately");
        using(var proc=Process.GetCurrentProcess())
        using(var ev=EventWaitHandle.OpenExisting(@"Local\Coroxy.Monitor.Update."+proc.Id))ev.Set();
        for(int i=0;i<60&&hidden.IsLoaded;i++)await Task.Delay(25);
        Require(!hidden.IsLoaded&&count==prompts,"update while hidden");
      }
    }
    [STAThread] public static int Main(string[] args){
      Console.OutputEncoding=new System.Text.UTF8Encoding(false);
      preview=args.Contains("preview");
      var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
      EventManager.RegisterClassHandler(typeof(Window),FrameworkElement.LoadedEvent,new RoutedEventHandler(OnLoaded));
      app.Dispatcher.BeginInvoke(new Action(async delegate{
        try{if(args.Contains("restart"))await CheckRestart();else await Check();app.Shutdown(0);}
        catch(Exception ex){Console.Error.WriteLine(ex);app.Shutdown(1);}
      }));
      return app.Run();
    }
  }
}
