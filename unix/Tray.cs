using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Tmds.DBus.Protocol;

namespace Coroxy;

sealed partial class Dashboard {
    WindowState restoreState=WindowState.Normal;
    TrayIcon tray;
    bool deciding,exiting;

    void BindTray(){
        using var image=AssetLoader.Open(new Uri("avares://Coroxy/Assets/Coroxy.png"));
        Icon=new WindowIcon(image);
        PropertyChanged+=(_,e)=>{
            if(e.Property!=WindowStateProperty||exiting)return;
            if(WindowState!=WindowState.Minimized)restoreState=WindowState;
            else if(IsVisible)RequestTray(false);
        };
        Closing+=(_,e)=>{
            if(exiting||e.Cancel||e.CloseReason!=WindowCloseReason.WindowClosing)return;
            e.Cancel=true;
            RequestTray(true);
        };
        Closed+=(_,_)=>{exiting=true;tray?.Dispose();};
    }

    // A session bus alone doesn't guarantee that a panel will show our icon.
    static MessageBuffer HostQuery(){
        const string watcher="org.kde.StatusNotifierWatcher";
        using var writer=Connection.Session.GetMessageWriter();
        writer.WriteMethodCallHeader(destination:watcher,path:"/StatusNotifierWatcher",
            @interface:"org.freedesktop.DBus.Properties",member:"Get",signature:"ss");
        writer.WriteString(watcher);
        writer.WriteString("IsStatusNotifierHostRegistered");
        return writer.CreateMessage();
    }
    static async Task<bool> TrayAvailable(){
        if(Platform.Mac)return true;
        try{
            return await Connection.Session.CallMethodAsync(HostQuery(),
                static (msg,_)=>msg.GetBodyReader().ReadVariantValue().GetBool()).WaitAsync(TimeSpan.FromSeconds(2));
        }catch{return false;}
    }

    void RequestTray(bool closing){
        if(deciding||exiting)return;
        deciding=true;
        Dispatcher.UIThread.Post(async ()=>{
            try{
                if(exiting)return;
                if(WindowState==WindowState.Minimized)WindowState=restoreState;
                var available=await TrayAvailable();
                if(exiting)return;
                var text=new TrayPrompt(closing,false,Platform.Mac);
                var choice=await AskTray(text,available);
                if(exiting||choice==TrayChoice.Cancel)return;
                if(choice==TrayChoice.Default){
                    if(closing)QuitMonitor();
                    else WindowState=WindowState.Minimized;
                    return;
                }
                if(!available||!await TrayAvailable()){
                    bottom.Text="트레이를 사용할 수 없어 창을 열어 두었습니다.";
                    return;
                }
                if(exiting)return;
                tray??=MakeTray(text);
                tray.IsVisible=true;
                timer.Stop();
                Hide();
            }catch{
                if(!exiting){
                    RestoreMonitor();
                    bottom.Text="트레이를 사용할 수 없어 창을 열어 두었습니다.";
                }
            }finally{deciding=false;}
        });
    }
    Task<TrayChoice> AskTray(TrayPrompt text,bool available){
        var dialog=new Window{Title=text.Caption,Width=474,SizeToContent=SizeToContent.Height,
            CanResize=false,CanMinimize=false,CanMaximize=false,ShowInTaskbar=false,FontFamily=FontFamily,
            Background=Brushes.White,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var body=new StackPanel{Margin=new Thickness(24,21,24,20),Spacing=10};
        body.Children.Add(Text(available?text.Title:text.NoTrayTitle,19,Navy,true));
        var info=Text(available?text.Detail:text.NoTrayDetail,13,Muted);
        info.TextWrapping=TextWrapping.Wrap;info.LineHeight=22;body.Children.Add(info);
        var cancel=Btn("취소");var normal=Btn(text.DefaultLabel);var hide=Btn(text.HideLabel);
        cancel.Click+=(_,_)=>dialog.Close(TrayChoice.Cancel);
        normal.Click+=(_,_)=>dialog.Close(TrayChoice.Default);
        hide.Click+=(_,_)=>dialog.Close(TrayChoice.Hide);
        dialog.KeyDown+=(_,e)=>{if(e.Key==Key.Escape)dialog.Close(TrayChoice.Cancel);};
        Choose(hide,true);hide.IsEnabled=available;hide.IsDefault=available;
        var actions=Line(cancel,normal,hide);actions.HorizontalAlignment=HorizontalAlignment.Right;
        actions.Margin=new Thickness(0,10,0,0);body.Children.Add(actions);dialog.Content=body;
        return dialog.ShowDialog<TrayChoice>(this);
    }
    TrayIcon MakeTray(TrayPrompt text){
        var open=new NativeMenuItem("창 열기");
        var quit=new NativeMenuItem(text.QuitLabel);
        open.Click+=(_,_)=>RestoreMonitor();quit.Click+=(_,_)=>QuitMonitor();
        var menu=new NativeMenu{Items={open,new NativeMenuItemSeparator(),quit}};
        var icon=new TrayIcon{Icon=Icon,ToolTipText="Coroxy",Menu=menu};
        icon.Clicked+=(_,_)=>RestoreMonitor();
        return icon;
    }
    void RestoreMonitor(){
        if(exiting)return;
        if(!IsVisible)Show();
        if(WindowState==WindowState.Minimized)WindowState=restoreState;
        if(tray!=null)tray.IsVisible=false;
        timer.Start();Activate();
    }
    void QuitMonitor(){
        if(exiting)return;
        exiting=true;
        Close();
    }
}
