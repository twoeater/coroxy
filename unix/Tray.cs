using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Tmds.DBus.Protocol;

namespace Coroxy;

sealed partial class Dashboard {
    WindowState restoreState=WindowState.Normal;
    TrayIcon tray;
    readonly TrayPreferences preferences=new(false);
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
                preferences.Reload();
                var choice=preferences.ActionFor(closing,true);
                if(!closing&&choice==TrayChoice.Default&&WindowState==WindowState.Minimized)return;
                if(WindowState==WindowState.Minimized)WindowState=restoreState;
                if(choice!=TrayChoice.Default){
                    bool available=await TrayAvailable();
                    if(exiting)return;
                    choice=preferences.ActionFor(closing,available);
                    if(choice==TrayChoice.Ask){
                        var dialog=TrayDialog.Prompt(this,preferences,closing,available);
                        await dialog.ShowDialog(this);
                        choice=dialog.Choice;
                        if(choice==TrayChoice.Hide&&!await TrayAvailable()){
                            bottom.Text="트레이를 사용할 수 없어 창을 열어 두었습니다.";
                            return;
                        }
                    }
                }
                if(exiting||choice==TrayChoice.Cancel)return;
                if(choice==TrayChoice.Default){
                    if(closing)QuitMonitor();
                    else WindowState=WindowState.Minimized;
                    return;
                }
                tray??=MakeTray();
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
    TrayIcon MakeTray(){
        var open=new NativeMenuItem("창 열기");
        var quit=new NativeMenuItem("모니터 종료");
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
