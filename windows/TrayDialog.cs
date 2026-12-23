using System;
#if COROXY_UNIX
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Weight=Avalonia.Media.FontWeight;
#else
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Weight=System.Windows.FontWeights;
#endif

namespace Coroxy {
  // Both desktops use the same settings and the same confirmation flow.
  sealed class TrayDialog:Window {
    readonly StackPanel body=new StackPanel{Margin=new Thickness(24,21,24,20)};
    readonly StackPanel actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
    readonly TextBlock error=new TextBlock{Foreground=Brushes.Firebrick,TextWrapping=TextWrapping.Wrap};
    readonly TrayPreferences preferences;
    readonly Window parent;
    readonly bool mac;
    public TrayChoice Choice{get;private set;}
    static SolidColorBrush Brush(int rgb){
      return new SolidColorBrush(Color.FromRgb((byte)(rgb>>16),(byte)(rgb>>8),(byte)rgb));
    }
    TrayDialog(Window owner,TrayPreferences prefs){
      parent=owner;preferences=prefs;
      WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
      Width=474;SizeToContent=SizeToContent.Height;Background=Brushes.White;FontFamily=owner.FontFamily;FontSize=13;
#if COROXY_UNIX
      mac=Platform.Mac;CanResize=CanMinimize=CanMaximize=false;Icon=owner.Icon;
#else
      mac=false;Owner=owner;ResizeMode=ResizeMode.NoResize;
#endif
      Content=body;
      KeyDown+=(sender,e)=>{if(e.Key==Key.Escape){e.Handled=true;Close();}};
      AddButton("취소",false,delegate{Close();});
    }
    void Heading(string caption,string title){
      Title=caption;
      body.Children.Add(new TextBlock{Text=title,FontSize=19,FontWeight=Weight.Bold,Foreground=Brush(0x11263B)});
    }
    void Note(string text){
      body.Children.Add(new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap,LineHeight=22,
        Foreground=Brush(0x435B72),Margin=new Thickness(0,10,0,0)});
    }
    void Finish(){
      body.Children.Add(error);
      actions.Margin=new Thickness(0,18,0,0);body.Children.Add(actions);
    }
    Button AddButton(string text,bool primary,Action click){
      var button=new Button{Content=text,MinWidth=70,MinHeight=34,IsDefault=primary,
        HorizontalContentAlignment=HorizontalAlignment.Center,VerticalContentAlignment=VerticalAlignment.Center,
        Padding=new Thickness(14,7,14,7),Margin=new Thickness(7,0,0,0)};
#if COROXY_UNIX
      button.CornerRadius=new CornerRadius(6);button.Background=Brushes.White;
      button.Foreground=Brush(0x334960);button.BorderBrush=Brush(0xD9E2EB);
#else
      button.Style=parent.TryFindResource(typeof(Button)) as Style;
#endif
      if(primary){button.Background=button.BorderBrush=Brush(0x006E60);button.Foreground=Brushes.White;}
      button.Click+=delegate{click();};actions.Children.Add(button);return button;
    }
    bool Save(TrayChoice minimize,TrayChoice close){
      if(preferences.Save(minimize,close))return true;
      error.Margin=new Thickness(0,10,0,0);
      error.Text="창 설정을 저장할 수 없습니다. 폴더 쓰기 권한을 확인하세요.";
      return false;
    }
    public static TrayDialog Prompt(Window owner,TrayPreferences prefs,bool closing,bool available){
      var d=new TrayDialog(owner,prefs);
      var text=new TrayPrompt(closing,prefs.Probe,d.mac);
      d.Heading(text.Caption,available?text.Title:text.NoTrayTitle);
      d.Note(available?text.Detail:text.NoTrayDetail);
      var remember=new CheckBox{Content=text.RememberLabel,Foreground=Brush(0x223A52),
        Margin=new Thickness(0,14,0,0),VerticalContentAlignment=VerticalAlignment.Center};
      d.body.Children.Add(remember);
      Action<TrayChoice> choose=choice=>{
        if(remember.IsChecked==true&&!d.Save(closing?prefs.Minimize:choice,closing?choice:prefs.Close))return;
        d.Choice=choice;d.Close();
      };
      d.AddButton(text.DefaultLabel,false,()=>choose(TrayChoice.Default));
      d.AddButton(text.HideLabel,available,()=>choose(TrayChoice.Hide)).IsEnabled=available;
      d.Finish();return d;
    }
    static readonly TrayChoice[] Options={TrayChoice.Ask,TrayChoice.Hide,TrayChoice.Default};
    ComboBox Option(string label,TrayPrompt prompt,TrayChoice value){
      var row=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(0,12,0,0)};
      row.Children.Add(new TextBlock{Text=label,Width=146,FontWeight=Weight.SemiBold,
        VerticalAlignment=VerticalAlignment.Center,Foreground=Brush(0x223A52)});
      var pick=new ComboBox{ItemsSource=new[]{"매번 묻기",prompt.HideLabel,prompt.DefaultLabel},
        SelectedIndex=Array.IndexOf(Options,value),MinHeight=35,Width=266,Padding=new Thickness(10,6,10,6),
        VerticalContentAlignment=VerticalAlignment.Center};
      AutomationProperties.SetName(pick,label);
      row.Children.Add(pick);body.Children.Add(row);return pick;
    }
    public static TrayDialog Settings(Window owner,TrayPreferences prefs){
      prefs.Reload();
      var d=new TrayDialog(owner,prefs);
      var close=new TrayPrompt(true,prefs.Probe,d.mac);
      d.Heading("Coroxy   ·   창 설정",prefs.Probe?"프로브 창 동작":"모니터 창 동작");
      var min=d.Option("최소화할 때",new TrayPrompt(false,prefs.Probe,d.mac),prefs.Minimize);
      var exit=d.Option("닫을 때",close,prefs.Close);
      d.Note(close.Detail);
      d.AddButton("저장",true,delegate{
        if(min.SelectedIndex>=0&&exit.SelectedIndex>=0&&d.Save(Options[min.SelectedIndex],Options[exit.SelectedIndex]))d.Close();
      });
      d.Finish();return d;
    }
  }
}
