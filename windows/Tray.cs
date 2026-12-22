using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Drawing=System.Drawing;
using Forms=System.Windows.Forms;

namespace Coroxy {
  sealed class MonitorTray:IDisposable {
#if COROXY_TEST
    static readonly string ShowEvent=@"Local\Coroxy.Monitor.Test."+Guid.NewGuid().ToString("N");
#else
    const string ShowEvent=@"Local\Coroxy.Monitor.Show";
#endif
    readonly Window window;
    readonly Application app;
    readonly bool probe;
    readonly EventWaitHandle show,update;
    readonly RegisteredWaitHandle showWait,updateWait;
    WindowState previous=WindowState.Normal;
    Forms.NotifyIcon icon;
    Drawing.Icon image;
    HwndSource source;
    Window question;
    bool deciding,exiting,disposed;

    public MonitorTray(Window owner,bool isProbe){
      window=owner;probe=isProbe;app=Application.Current;
      window.SourceInitialized+=OnSource;
      window.StateChanged+=OnState;
      window.Closing+=OnClosing;
      app.SessionEnding+=OnSessionEnding;
      // A hidden window has no Process.MainWindowHandle. Use session-local
      // signals for a second shortcut launch and a verified installer update.
      if(!probe){
        show=new EventWaitHandle(false,EventResetMode.AutoReset,ShowEvent);
        showWait=Listen(show,Restore);
      }
      using(var p=Process.GetCurrentProcess())
        update=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\Coroxy.Monitor.Update."+p.Id);
      updateWait=Listen(update,Quit);
    }
    static RegisteredWaitHandle Listen(EventWaitHandle signal,Action action){
      var ui=Dispatcher.CurrentDispatcher;
      return ThreadPool.RegisterWaitForSingleObject(signal,delegate{
        if(!ui.HasShutdownStarted)ui.BeginInvoke(action);
      },null,Timeout.Infinite,false);
    }
    public static bool Wake(){
      EventWaitHandle handle;
      if(!EventWaitHandle.TryOpenExisting(ShowEvent,out handle))return false;
      using(handle)return handle.Set();
    }
    void OnSource(object sender,EventArgs args){
      source=HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
      source.AddHook(InterceptMinimize);
    }
    IntPtr InterceptMinimize(IntPtr hwnd,int msg,IntPtr wp,IntPtr lp,ref bool handled){
      // Intercept the title-bar command before the window animates away.
      if(msg==0x0112&&(wp.ToInt64()&0xfff0)==0xf020&&!exiting&&!deciding){
        handled=true;Request(false);
      }
      return IntPtr.Zero;
    }
    void OnState(object sender,EventArgs args){
      if(window.WindowState!=WindowState.Minimized){previous=window.WindowState;return;}
      if(!exiting&&!deciding&&window.IsVisible)Request(false);
    }
    void OnClosing(object sender,CancelEventArgs args){
      if(exiting||disposed||args.Cancel)return;
      args.Cancel=true;
      Request(true);
    }
    void OnSessionEnding(object sender,SessionEndingCancelEventArgs args){
      exiting=true;
      if(question!=null)question.Close();
    }
    void Request(bool closing){
      if(deciding||disposed||exiting)return;
      deciding=true;
      // Wait for the native close/minimize notification to unwind. WPF won't
      // let us change visibility while the window is still closing.
      window.Dispatcher.BeginInvoke(new Action(delegate{
        try{
          if(disposed||exiting)return;
          if(window.WindowState==WindowState.Minimized)window.WindowState=previous;
          var choice=Ask(new TrayPrompt(closing,probe,false));
          if(exiting||disposed||choice==TrayChoice.Cancel)return;
          if(choice==TrayChoice.Hide){
            try{ShowIcon();window.Hide();}
            catch{
              Restore();
              MessageBox.Show(window,"트레이 아이콘을 만들 수 없어 창을 열어 두었습니다.","Coroxy");
            }
          }else if(closing)Quit();
          else window.WindowState=WindowState.Minimized;
        }finally{deciding=false;}
      }));
    }
    TrayChoice Ask(TrayPrompt text){
      var result=TrayChoice.Cancel;
      var dialog=new Window{Owner=window,Title=text.Caption,WindowStartupLocation=WindowStartupLocation.CenterOwner,
        ShowInTaskbar=false,Width=474,SizeToContent=SizeToContent.Height,ResizeMode=ResizeMode.NoResize,
        Background=Brushes.White,FontFamily=window.FontFamily,FontSize=13};
      var content=new StackPanel{Margin=new Thickness(24,21,24,20)};
      content.Children.Add(new TextBlock{Text=text.Title,FontSize=19,FontWeight=FontWeights.Bold,Foreground=Brush(0x11263B)});
      content.Children.Add(new TextBlock{Text=text.Detail,TextWrapping=TextWrapping.Wrap,LineHeight=22,
        Foreground=Brush(0x435B72),Margin=new Thickness(0,10,0,20)});
      var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
      foreach(var choice in new[]{TrayChoice.Cancel,TrayChoice.Default,TrayChoice.Hide}){
        var button=new Button{Content=choice==TrayChoice.Hide?text.HideLabel:choice==TrayChoice.Default?text.DefaultLabel:"취소",
          IsCancel=choice==TrayChoice.Cancel,IsDefault=choice==TrayChoice.Hide,MinWidth=70,
          Style=window.TryFindResource(typeof(Button)) as Style,Margin=new Thickness(7,0,0,0)};
        if(choice==TrayChoice.Hide){button.Background=button.BorderBrush=Brush(0x006E60);button.Foreground=Brushes.White;}
        button.Click+=delegate{result=choice;dialog.Close();};
        actions.Children.Add(button);
      }
      content.Children.Add(actions);dialog.Content=content;
      question=dialog;
      try{dialog.ShowDialog();}finally{question=null;}
      return result;
    }
    static SolidColorBrush Brush(int rgb){
      return new SolidColorBrush(Color.FromRgb((byte)(rgb>>16),(byte)(rgb>>8),(byte)rgb));
    }
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
    static Drawing.Icon Logo(){
      using(var bitmap=new Drawing.Bitmap(32,32))
      using(var g=Drawing.Graphics.FromImage(bitmap))
      using(var background=new Drawing.SolidBrush(Drawing.Color.FromArgb(17,38,59)))
      using(var stroke=new Drawing.Pen(Drawing.Color.FromArgb(101,223,194),3.5f)){
        g.SmoothingMode=Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.FillEllipse(background,0,0,32,32);
        stroke.StartCap=stroke.EndCap=Drawing.Drawing2D.LineCap.Round;
        g.DrawArc(stroke,6,6,20,20,45,270);g.DrawLine(stroke,16,16,26,16);
        var handle=bitmap.GetHicon();
        try{using(var borrowed=Drawing.Icon.FromHandle(handle))return (Drawing.Icon)borrowed.Clone();}
        finally{DestroyIcon(handle);}
      }
    }
    void ShowIcon(){
      if(GetShellWindow()==IntPtr.Zero)throw new InvalidOperationException();
      if(icon==null){
        image=Logo();
        var menu=new Forms.ContextMenuStrip();
        menu.Items.Add("창 열기",null,delegate{Restore();});
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(probe?"프로브 창 종료":"모니터 종료",null,delegate{Quit();});
        icon=new Forms.NotifyIcon{Text=window.Title,Icon=image,ContextMenuStrip=menu};
        icon.MouseClick+=delegate(object sender,Forms.MouseEventArgs e){if(e.Button==Forms.MouseButtons.Left)Restore();};
      }
      icon.Visible=true;
    }
    void Restore(){
      if(exiting||disposed)return;
      if(question!=null){question.Activate();return;}
      if(!window.IsVisible)window.Show();
      if(window.WindowState==WindowState.Minimized)window.WindowState=previous;
      window.Activate();
      if(icon!=null)icon.Visible=false;
    }
    void Quit(){
      if(exiting||disposed)return;
      exiting=true;
      if(question!=null)question.Close();
      window.Close();
    }
    public void Dispose(){
      if(disposed)return;
      disposed=true;
      if(source!=null&&!source.IsDisposed)source.RemoveHook(InterceptMinimize);
      window.SourceInitialized-=OnSource;window.StateChanged-=OnState;window.Closing-=OnClosing;
      app.SessionEnding-=OnSessionEnding;
      if(showWait!=null){showWait.Unregister(null);show.Dispose();}
      updateWait.Unregister(null);update.Dispose();
      if(icon!=null){icon.Visible=false;icon.ContextMenuStrip.Dispose();icon.Dispose();}
      if(image!=null)image.Dispose();
    }
  }
}
