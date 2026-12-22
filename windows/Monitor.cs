using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Input;
using System.Reflection;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace Coroxy {
  sealed class Dashboard{
    readonly Window w;
    readonly string path;
    readonly ProbeWindow probe;
    readonly DispatcherTimer clock=new DispatcherTimer();
    readonly List<TextBlock> values=new List<TextBlock>(), legends=new List<TextBlock>();
    readonly Dictionary<string,string> heads=new Dictionary<string,string>();
    Dictionary<string,string> health=new Dictionary<string,string>();
    List<Entry> rows=new List<Entry>();
    string active="",turn="",rev="",treeHash="",picked="";
    bool calls,compacts,follow=true,changing,loaded,demo;
    DateTime day;
    static readonly string home=AppDomain.CurrentDomain.BaseDirectory;
    T El<T>(string k)where T:FrameworkElement{return (T)w.FindName(k);}
    Button B(string k){return El<Button>(k);}
    ComboBox C(string k){return El<ComboBox>(k);}
    TextBlock T(string k){return El<TextBlock>(k);}
    DataGrid Grid{get{return El<DataGrid>("Rows");}}
    TreeView Tree{get{return El<TreeView>("Tree");}}
    string H(string k,string fallback=""){string v;return health.TryGetValue(k,out v)?v:fallback;}
    static Brush Color(string s){var b=(SolidColorBrush)new BrushConverter().ConvertFromString(s);b.Freeze();return b;}
    static void Start(string file,string args){
      var p=new ProcessStartInfo(file,args);p.UseShellExecute=false;p.CreateNoWindow=true;p.WorkingDirectory=home;Process.Start(p);
    }
    [STAThread]public static int Main(string[] args){
      try{
        if(args.Length==1&&args[0]=="--launch"){
          string message=RunAction("Launch");
          if(message.Length>0 && !message.StartsWith("기존 프로필로"))MessageBox.Show(message,"Coroxy");
          return 0;
        }
        bool preview=args.Length==3&&args[0]=="--preview";
        if(args.Length>=1&&(args[0]=="--probe"||args[0]=="--check-probe")){
          var logs=Path.GetFullPath(args.Length==2?args[1]:Path.Combine(home,"..","Coroxy-ProxyProbe","logs"));
          if(!Directory.Exists(logs)||(File.GetAttributes(logs)&FileAttributes.ReparsePoint)!=0)return 9;
          using(var reader=new ProbeWindow(logs)){
            var viewer=new Application();
            var dashboard=new Dashboard(null,false,reader);
            if(args[0]=="--check-probe"){
              dashboard.clock.Stop();
              for(int i=0;i<150;i++){
                dashboard.Tick();
                if(dashboard.loaded&&dashboard.rows.Any(x=>x.EngineUs>0&&x.Parent!=null)&&dashboard.Grid.Items.Count>0)return 0;
                Thread.Sleep(100);
              }
              return 8;
            }
            using(new MonitorTray(dashboard.w,true))viewer.Run(dashboard.w);
          }
          return 0;
        }
        bool check=args.Length==1&&args[0]=="--check-ui";
        bool unique;
        using(var guard=new Mutex(true,preview?null:@"Local\CoroxyStatsV1",out unique)){
          if(!unique&&!preview){if(!check)BringForward();return 0;}
          var app=new Application();
          var db=preview?args[1]:Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Coroxy","Data","coroxy.sqlite");
          var ui=new Dashboard(db,preview);
          if(preview){ui.Preview(args[2]);return 0;}
          if(check){
            ui.w.ShowInTaskbar=false;ui.w.ShowActivated=false;ui.w.Opacity=0;
            ui.w.ContentRendered+=delegate{ui.w.Close();};
            app.Run(ui.w);
            return ui.loaded&&ui.Grid.Items.Count>0?0:8;
          }
          if(!ui.Online())Start(Path.Combine(home,"Coroxy.Host.exe"),"--user");
          using(new MonitorTray(ui.w,false))app.Run(ui.w);
        }
        return 0;
      }catch(Exception e){
        if(args.Length>0){var msg=Encoding.UTF8.GetBytes(e.GetType().Name+" "+e.StackTrace);Console.OpenStandardError().Write(msg,0,msg.Length);}
        else MessageBox.Show("화면을 열 수 없습니다. 설치 폴더와 Windows 구성 요소를 확인해 주세요. ("+e.GetType().Name+")","Coroxy");
        return 1;
      }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h,int n);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    static void BringForward(){
      if(MonitorTray.Wake())return;
      foreach(var p in Process.GetProcessesByName("Coroxy")){
        if(p.MainWindowHandle==IntPtr.Zero)continue;
        ShowWindow(p.MainWindowHandle,9);SetForegroundWindow(p.MainWindowHandle);break;
      }
    }
    Dashboard(string database,bool preview,ProbeWindow reader=null){
      path=database;demo=preview;probe=reader;
      using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))w=(Window)XamlReader.Load(stream);
      if(probe!=null){
        w.Title="Coroxy   ·   프로브 통계";
        B("Settings").Content="수집 상태";
      }
      if(!demo){w.Width=Math.Min(SystemParameters.WorkArea.Width*.94,1610);w.Height=Math.Min(SystemParameters.WorkArea.Height*.93,900);}
      foreach(string k in Overview.Captions)Card(k);
      Column("시각","Time",108,0,true);Column("상태","Status",75);Column("구분","Source",69);
      Column("채팅 · 턴","Topic",103,1.5);Column("모델 표기","Model",123,1.05);
      Column("추론 강도","EffortText",103);Column("속도","TierText",115);
      Column("입력","InText",69,0,true);Column("출력","OutText",58,0,true);
      Column("소요","Elapsed",75,0,true);Column("TPS","Tps",56,0,true);Column("환산 USD","Cost",107,0,true);
      Column("라우팅","Route",85);
      C("Source").ItemsSource=new[]{"전체 제품","Codex","ChatGPT"};C("Source").SelectedIndex=0;
      C("EffortFilter").ItemsSource=new[]{"전체 강도","max","xhigh","high","medium","low","minimal","none","ultra","persistent","light","standard","extended","heavy","미확인"};
      C("TierFilter").ItemsSource=new[]{"전체 속도","Fast","Fast 요청","Fast 확인","Fast → 표준","Standard","Ultrafast","Flex","Batch","Auto","Fast 꺼짐","미확인"};
      C("EffortFilter").SelectedIndex=C("TierFilter").SelectedIndex=0;
      C("Filter").ItemsSource=new[]{"모든 상태","진행 중","라우팅 점검","오류·중단","비용 미산정","프록시 관측"};C("Filter").SelectedIndex=0;
      Months();
      C("Period").SelectionChanged+=(o,e)=>{if(!changing)Reset();};
      C("Source").SelectionChanged+=(o,e)=>{if(!changing)Reset();};
      C("Filter").SelectionChanged+=(o,e)=>{if(!changing)Refresh();};
      C("EffortFilter").SelectionChanged+=(o,e)=>{if(!changing)Refresh();};
      C("TierFilter").SelectionChanged+=(o,e)=>{if(!changing)Refresh();};
      El<TextBox>("Search").TextChanged+=(o,e)=>{T("SearchHint").Visibility=El<TextBox>("Search").Text.Length>0?Visibility.Hidden:Visibility.Visible;Reset();};
      B("All").Click+=(o,e)=>{El<TextBox>("Search").Clear();Reset();};
      B("Turns").Click+=(o,e)=>{calls=compacts=false;turn="";follow=true;Refresh();};
      B("Calls").Click+=(o,e)=>{calls=true;compacts=false;follow=true;Refresh();};
      B("Compacts").Click+=(o,e)=>{calls=compacts=true;follow=true;Refresh();};
      B("ClearTurn").Click+=(o,e)=>{turn="";Refresh();};
      B("Drill").Click+=(o,e)=>Drill();
      B("Settings").Click+=(o,e)=>Settings();
      B("Follow").Click+=(o,e)=>{follow=!follow;Refresh();};
      Tree.SelectedItemChanged+=(o,e)=>{
        var node=e.NewValue as TreeViewItem;
        if(changing||node==null)return;
        active=(string)node.Tag;turn="";follow=true;Refresh();
      };
      Grid.SelectionChanged+=(o,e)=>{if(!changing&&Grid.SelectedItem!=null){follow=false;B("Follow").Content="선택 고정";Details();}};
      Grid.MouseDoubleClick+=(o,e)=>Drill();
      Tick();clock.Interval=TimeSpan.FromMilliseconds(1050);clock.Tick+=(o,e)=>Tick();if(!demo)clock.Start();
      if(!demo)w.IsVisibleChanged+=delegate{
        if(!w.IsVisible)clock.Stop();
        else if(!clock.IsEnabled){Tick();clock.Start();}
      };
      w.Closed+=(o,e)=>clock.Stop();
    }
    void Months(){
      changing=true;day=DateTime.Today;
      var periods=new List<string>{"보관 기간 전체","오늘","이번 달"};
      for(int i=1;i<=3;i++)periods.Add(day.AddMonths(-i).ToString("yyyy년 M월"));
      C("Period").ItemsSource=periods;C("Period").SelectedIndex=0;
      T("Retention").Text="보관   "+day.AddMonths(-3).ToString("yyyy.MM")+"  –  "+day.ToString("yyyy.MM");
      changing=false;
    }
    TrendWindow chart;
    int chartPeriod;
    void OpenTrend(int index){
      var query=new TrendQuery(index,T("Head").Text,active,C("Source").SelectedIndex>0?C("Source").SelectedItem as string:null,
        El<TextBox>("Search").Text.Trim(),turn,C("Period").SelectedIndex,
        C("EffortFilter").SelectedIndex>0?C("EffortFilter").SelectedItem as string:null,
        C("TierFilter").SelectedIndex>0?C("TierFilter").SelectedItem as string:null,ByMode);
      chart=new TrendWindow(w,query,chartPeriod,rows);
      try{chart.ShowDialog();}
      finally{chartPeriod=chart.Period;chart=null;}
    }
    void Card(string name){
      int index=values.Count;
      var stack=new StackPanel();
      stack.Children.Add(new TextBlock{Text=name,Style=(Style)w.Resources["Hint"],FontWeight=FontWeights.SemiBold});
      var n=new TextBlock{FontSize=24,FontFamily=new FontFamily("Segoe UI"),FontWeight=FontWeights.SemiBold,
        Foreground=Color(name.Contains("USD")?"#007966":"#192F47"),Margin=new Thickness(0,2,0,3)};
      var box=new Viewbox{Stretch=Stretch.Uniform,StretchDirection=StretchDirection.DownOnly,Height=38,HorizontalAlignment=HorizontalAlignment.Left,Child=n};
      stack.Children.Add(box);values.Add(n);
      var legend=new TextBlock{Style=(Style)w.Resources["Hint"],FontSize=11};
      stack.Children.Add(legend);legends.Add(legend);
      El<UniformGrid>("Cards").Children.Add(TrendWindow.Card(w,stack,name,()=>OpenTrend(index)));
    }
    void Value(int i,string n,string label){values[i].Text=n;legends[i].Text=label;legends[i].ToolTip=label;}
    void Column(string head,string key,double px,double star=0,bool right=false){
      var style=new Style(typeof(TextBlock));
      style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis));
      if(right)style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty,TextAlignment.Right));
      if(key=="Status"||key=="Route"){
        foreach(string val in new[]{"● 진행 중","변경 확인","명칭 불일치","변경·불일치","오류","값 충돌","중단","미확인"}){
          var t=new DataTrigger{Binding=new Binding(key),Value=val};
          t.Setters.Add(new Setter(TextBlock.ForegroundProperty,Color(val=="● 진행 중"?"#007B68":val=="미확인"?"#738496":"#AB5513")));
          style.Triggers.Add(t);
        }
      }
      if(key=="TierText"){
        var changed=new DataTrigger{Binding=new Binding(key),Value="Fast → Standard"};
        changed.Setters.Add(new Setter(TextBlock.ForegroundProperty,Color("#A34D13")));
        style.Triggers.Add(changed);
        foreach(string val in new[]{"Fast","Ultrafast"}){
          var t=new DataTrigger{Binding=new Binding("TierKey"),Value=val};
          t.Setters.Add(new Setter(TextBlock.ForegroundProperty,Color("#007662")));
          t.Setters.Add(new Setter(TextBlock.FontWeightProperty,FontWeights.SemiBold));style.Triggers.Add(t);
        }
      }
      style.Setters.Add(new Setter(TextBlock.ToolTipProperty,new Binding(key=="TierText"||key=="EffortText"?"ModeDetail":key)));
      Grid.Columns.Add(new DataGridTextColumn{Header=head,Binding=new Binding(key),ElementStyle=style,
        MinWidth=px,Width=new DataGridLength(star>0?star:px,star>0?DataGridLengthUnitType.Star:DataGridLengthUnitType.Pixel)});
    }
    bool Online(){return Math.Abs(Entry.Now-Entry.L(H("beat")))<12000;}
    void Tick(){
      if(day!=DateTime.Today){Months();rev="";}
      bool update=!loaded;
      try{
        if(probe!=null){
          List<Entry> snapshot;
          loaded=probe.Read(out snapshot,out health);
          if(loaded&&rev!=H("revision")){rows=snapshot;rev=H("revision");update=true;}
        }else using(var db=new Store(path)){
          health=db.Health();
          if(rev!=H("revision")||!loaded){
            rows=db.All();rev=H("revision");update=true;loaded=true;
          }
        }
      }catch{if(!loaded)health.Clear();}
      bool up=Online(),ready=H("regular")=="ready";
      T("Status").Text=demo?"●   모의 데이터":!up?"●   수집기 연결 대기":!ready?"●   기록 수집 · 프록시 대기":H("mode")=="service"?"●   Windows 서비스 실행 중":"●   사용자 수집기 실행 중";
      T("Status").Foreground=Color(up&&ready?"#69E1C4":"#F7C578");
      T("Stamp").Text=(up?"갱신  "+Entry.Local(Entry.L(H("beat"))).ToString("HH:mm:ss"):"연결 관리에서 상태 확인")+"   ·   "+(ready&&up?"프록시 준비":"중계 미확인");
      if(probe!=null){
        T("Status").Text=up?"●   프로브 기록 조회 중":"●   프로브 기록 대기";
        T("Status").Foreground=Color(up?"#69E1C4":"#F7C578");
        T("Stamp").Text="통계 로그 "+H("journals","0")+"개   ·   마지막 관측 "+Entry.At(Entry.L(H("callLast")));
      }
      if(chart!=null)chart.UpdateRows(rows);
      if(update)Refresh();
      else if(rows.Any(x=>x.State=="live")){Grid.Items.Refresh();Details();}
    }
    void Reset(){active="";turn="";treeHash="";follow=true;Refresh();}
    void Drill(){
      var item=Grid.SelectedItem as Entry;
      if(item==null||item.Call||item.Children==0)return;
      turn=item.Id;calls=true;compacts=item.Ordinary.Count==0;follow=true;C("Filter").SelectedIndex=0;Refresh();
    }
    void Mode(string key,bool chosen){
      B(key).Background=Color(chosen?"#163B52":"#FFFFFF");B(key).Foreground=Color(chosen?"#FFFFFF":"#304B61");
    }
    TreeViewItem Node(string caption,string id,bool parent){
      var header=new TextBlock{Text=caption,TextTrimming=TextTrimming.CharacterEllipsis,FontSize=parent?13:12,
        FontWeight=parent?FontWeights.SemiBold:FontWeights.Normal};
      header.SetBinding(FrameworkElement.MaxWidthProperty,new Binding("ActualWidth"){Source=Tree,Converter=new WidthLimit(parent?53:70)});
      return new TreeViewItem{Header=header,Tag=id,ToolTip=caption,IsSelected=active==id};
    }
    void Sidebar(List<Entry> list,bool search){
      var chats=list.GroupBy(x=>x.Chat).Select(g=>g.OrderByDescending(v=>v.Order).First()).OrderByDescending(v=>v.Order).ToList();
      var signature=string.Join(",",chats.Select(x=>x.Chat+x.Group+x.Label+x.Project))+(search?"s":"");
      if(signature==treeHash)return;
      treeHash=signature;
      var expanded=new HashSet<string>(Tree.Items.Cast<TreeViewItem>().Where(x=>x.IsExpanded).Select(x=>(string)x.Tag));
      Tree.Items.Clear();heads.Clear();
      var groups=chats.GroupBy(x=>x.Group).ToList();
      T("Count").Text="프로젝트·폴더 "+groups.Count+"    /    채팅 "+chats.Count;
      foreach(var g in groups){
        var a=g.First();
        var caption=a.Project;
        if(groups.Count(k=>k.First().Project==caption)>1)caption+=" · "+Entry.Short(g.Key);
        var group=Node(caption+"  ("+g.Count()+")",g.Key,true);
        heads[g.Key]=caption;group.IsExpanded=search||expanded.Contains(g.Key)||g.Any(x=>x.Chat==active);
        foreach(var chat in g){
          heads[chat.Chat]=chat.Label;
          var child=Node(chat.Label,chat.Chat,false);child.ToolTip=chat.Label+"  ·  "+chat.App+"  ·  "+Entry.Short(chat.Chat);
          group.Items.Add(child);
        }
        Tree.Items.Add(group);
      }
      if(Tree.Items.Count>0&&expanded.Count==0&&active=="")((TreeViewItem)Tree.Items[0]).IsExpanded=true;
    }
    bool Filter(Entry x){
      switch(C("Filter").SelectedIndex){
        case 1:return x.State=="live";case 2:return x.Routed||x.Mismatch||x.Conflict;
        case 3:return x.State=="stopped"||x.State=="lost"||x.State=="partial"||x.State=="error";
        case 4:return !x.Money.HasValue||x.SomeMissing;case 5:return x.Wire;default:return true;
      }
    }
    List<Entry> ByMode(List<Entry> scope){
      string effort=C("EffortFilter").SelectedIndex>0?(string)C("EffortFilter").SelectedItem:null;
      string tier=C("TierFilter").SelectedIndex>0?(string)C("TierFilter").SelectedItem:null;
      if(effort==null&&tier==null)return scope;
      // Match both predicates on the same call. A mixed turn contributes only matching calls.
      var result=scope.Where(x=>(x.Call||x.Children==0)&&(effort==null||effort==x.Effort.Key)&&
        (tier==null||tier==x.Tier.Key||(tier=="Fast 요청"&&x.Tier.Request=="Fast")||
        (tier=="Fast 확인"&&x.Tier.Report=="Fast")||
        (tier=="Fast → 표준"&&x.Tier.Request=="Fast"&&x.Tier.Report=="Standard"))).ToList();
      var children=result.Where(x=>x.Call&&x.Parent!=null).ToLookup(x=>x.Parent);
      foreach(var parent in scope.Where(x=>!x.Call&&x.Children>0)){
        var matches=children[parent.Id].ToList();
        if(matches.Count>0)result.Add(matches.Count==parent.Children?parent:parent.Subset(matches));
      }
      return result;
    }
    void Refresh(){
      if(changing)return;
      changing=true;
      try{
        int m=C("Period").SelectedIndex;
        var start=new DateTime(day.Year,day.Month,1);
        var from=m==1?day:m<1?start.AddMonths(-3):start.AddMonths(2-m);
        var until=m<=2?day.AddDays(1):from.AddMonths(1);
        long min=new DateTimeOffset(from).ToUnixTimeMilliseconds(),max=new DateTimeOffset(until).ToUnixTimeMilliseconds();
        var source=C("Source").SelectedIndex==0?"":C("Source").SelectedItem as string;
        string search=El<TextBox>("Search").Text.Trim();
        var slice=Overview.Slice(rows,min,max,source,search);
        Sidebar(slice,search!="");
        if(!heads.ContainsKey(active))active="";
        T("Head").Text=active==""?"전체 대화":heads[active];T("Head").ToolTip=T("Head").Text;
        B("All").Background=Color(active==""?"#116E69":"#223A52");
        var context=ByMode(slice.Where(x=>active==""||x.Chat==active||x.Group==active).ToList());
        T("Compression").Text=Overview.Show(context,turn,Value);
        var list=context.Where(x=>x.Call==calls&&x.Compact==compacts&&(turn==""||turn==x.Parent)&&Filter(x))
          .OrderByDescending(x=>x.State=="live").ThenByDescending(x=>x.Order).ToList();
        Mode("Turns",!calls);Mode("Calls",calls&&!compacts);Mode("Compacts",compacts);
        B("ClearTurn").Visibility=turn==""?Visibility.Collapsed:Visibility.Visible;
        B("Follow").Content=follow?"최신 순":"선택 고정";
        T("Subtitle").Text=from.ToString("yyyy.MM.dd")+" – "+until.AddDays(-1).ToString("yyyy.MM.dd")+"   ·   "+list.Count+"건 표시   ·   변경 확인 "+context.Where(x=>x.Routed).Select(x=>x.Parent??x.Id).Distinct().Count()+"   ·   명칭 불일치 "+context.Where(x=>x.Mismatch).Select(x=>x.Parent??x.Id).Distinct().Count();
        T("Empty").Text=loaded?"이 조건에 해당하는 "+(compacts?"문맥 압축":calls?"일반 호출":"응답")+" 기록이 없습니다.":"통계 저장소에 연결하고 있습니다.";
        T("Empty").Visibility=list.Count>0?Visibility.Collapsed:Visibility.Visible;
        Grid.ItemsSource=list;
        var focus=(!follow?list.Find(x=>x.Id==picked):null)??list.FirstOrDefault();
        if(focus!=null){Grid.SelectedItem=focus;Grid.ScrollIntoView(focus);}
        Details();
        T("Note").Text=Overview.Note;
      }finally{changing=false;}
    }
    void Details(){
      var e=Grid.SelectedItem as Entry;
      B("Drill").Visibility=e!=null&&!e.Call&&e.Children>0?Visibility.Visible:Visibility.Collapsed;
      if(e==null){
        T("DetailHead").Text="선택한 기록 없음";
        T("DetailOne").Text="프로젝트나 채팅을 선택하면 해당 통계를 조회할 수 있습니다.";
        T("DetailMode").Text=T("DetailTwo").Text=T("DetailThree").Text="";T("DetailCompact").Visibility=Visibility.Collapsed;return;
      }
      picked=e.Id;
      T("DetailHead").Text=e.DetailTitle;
      T("DetailOne").Text=e.Basis+"    "+(e.Requested==null&&e.Context!=null?"턴 설정  "+e.Context:"요청  "+(e.Requested??"—"))+"    응답 표기  "+(e.Actual??"—")+"    라우팅  "+e.Route;
      T("DetailMode").Text=e.ModeDetail;
      T("DetailTwo").Text=e.Timing;
      T("DetailThree").Text=e.Usage;
      T("DetailCompact").Text=e.CompressionText;
      T("DetailCompact").Visibility=T("DetailCompact").Text==""?Visibility.Collapsed:Visibility.Visible;
    }
    void Settings(){
      if(demo)return;
      if(probe!=null){
        MessageBox.Show(w,T("Stamp").Text+"\n사용량 파일 "+H("files","0")+"개   ·   읽기 오류 "+H("fileErrors","0")+"건\n"+
          Entry.Quota(health)+"\n\n이 창은 프로브의 통계 로그와 Codex 기록을 메모리에서 대조합니다. 프록시 설정은 유지됩니다.","Coroxy   ·   수집 상태");
        return;
      }
      var dlg=new Window{Title="Coroxy   ·   연결 관리",Owner=w,WindowStartupLocation=WindowStartupLocation.CenterOwner,
        SizeToContent=SizeToContent.Height,ResizeMode=ResizeMode.NoResize,Width=480,Background=Color("#F3F6FA"),FontFamily=w.FontFamily};
      var stack=new StackPanel{Margin=new Thickness(22)};
      stack.Children.Add(new TextBlock{Text=T("Status").Text,FontSize=18,FontWeight=FontWeights.Bold});
      string message="Coroxy "+H("version","—")+"    ·    "+H("runtime","—")+" 수집기    ·    내장 mitmproxy 12.3.2\n"+
        "HTTP 프록시    http://127.0.0.1:18765    ·    "+H("regular","—")+
        "\n최근 Codex 호출    "+Entry.At(Entry.L(H("callLast")))+"\n최근 일반 대화    "+Entry.At(Entry.L(H("chatLast")))+
        "\n사용량 파일 "+H("files","—")+"개   ·   진단 누락 "+H("gap","0")+"건   ·   TLS 오류 "+(Entry.L(H("tlsClientError"))+Entry.L(H("tlsServerError")))+"건"+
        "\n\nCodex의 .env에서 HTTP_PROXY, HTTPS_PROXY, ALL_PROXY를 위 주소로 지정한 뒤 앱을 다시 시작하세요. 전용 실행 버튼은 기존 앱을 완전히 종료한 뒤 사용하세요.";
      if(Entry.Quota(health)!="")message+="\n\n"+Entry.Quota(health);
      stack.Children.Add(new TextBlock{Text=message,TextWrapping=TextWrapping.Wrap,LineHeight=23,Margin=new Thickness(0,13,0,12)});
      foreach(string pair in new[]{"Launch|ChatGPT · Codex 앱을 프록시로 실행","Start|사용자 수집기 시작"}){
        var parts=pair.Split('|');string op=parts[0];
        var b=new Button{Content=parts[1],Margin=new Thickness(0,3,0,3),Style=(Style)w.Resources[typeof(Button)]};
        b.Click+=delegate{dlg.Close();Manage(op);};stack.Children.Add(b);
      }
      dlg.Content=stack;dlg.ShowDialog();
    }
    static string RunAction(string action){
      var ps=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),
        "-NoProfile -NonInteractive -File \""+Path.Combine(home,"Manage.ps1")+"\" -Action "+action);
      ps.UseShellExecute=false;ps.CreateNoWindow=true;ps.RedirectStandardOutput=true;ps.StandardOutputEncoding=Encoding.UTF8;
      using(var proc=Process.Start(ps)){var text=proc.StandardOutput.ReadToEnd();proc.WaitForExit();return text.Trim();}
    }
    async void Manage(string action){
      B("Settings").IsEnabled=false;
      try{
        string result=await System.Threading.Tasks.Task.Run(()=>RunAction(action));
        MessageBox.Show(w,result.Length>0?result:"연결 관리 명령을 완료하지 못했습니다.","Coroxy");
      }catch{MessageBox.Show(w,"연결 관리 명령을 실행하지 못했습니다.");}
      finally{B("Settings").IsEnabled=true;}
    }
    void Snapshot(string output){
      var content=(System.Windows.Controls.Grid)w.Content;
      content.Background=w.Background;
      content.Measure(new Size(1450,885));content.Arrange(new Rect(0,0,1450,885));content.UpdateLayout();
      if(!loaded||Grid.Items.Count==0||Tree.Items.Count==0)throw new Exception("No rows");
      var image=new RenderTargetBitmap(1450,885,96,96,PixelFormats.Pbgra32);image.Render(content);
      var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(image));using(var f=File.Create(output))enc.Save(f);
    }
    void Preview(string output){
      Snapshot(output);
      if(!Grid.Items.Cast<Entry>().Any(x=>x.TierKey=="혼합"))throw new Exception("Mixed tier");
      C("EffortFilter").SelectedItem="high";C("TierFilter").SelectedItem="Fast 확인";
      var match=Grid.Items.Cast<Entry>().FirstOrDefault();
      if(match==null||match.Children!=1||match.TierKey!="Fast"||match.EffortText!="high")throw new Exception("Mixed turn selection");
      C("EffortFilter").SelectedIndex=0;C("TierFilter").SelectedIndex=0;
      if(rows.Any(x=>x.Compact)){
        B("Compacts").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if(!compacts||Grid.Items.Count==0||Grid.Items.Cast<Entry>().Any(x=>!x.Compact)||T("DetailCompact").Text=="")
          throw new Exception("Compaction tab");
        Snapshot(Path.ChangeExtension(output,"compact.png"));
      }
      B("Calls").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
      if(!calls||Grid.Items.Count==0||Grid.Items.Cast<Entry>().Any(x=>x.Compact))throw new Exception("Missing call drilldown");
      C("TierFilter").SelectedItem="Fast 요청";
      if(!Grid.Items.Cast<Entry>().Any(x=>x.TierKey=="Standard"))throw new Exception("Downgraded request");
      if(!Grid.Items.Cast<Entry>().Any(x=>x.Tier.Report=="Auto"&&x.TierText=="Fast (요청)"))throw new Exception("Pending auto tier");
      C("TierFilter").SelectedItem="Fast → 표준";
      if(Grid.Items.Count==0||Grid.Items.Cast<Entry>().Any(x=>x.TierText!="Fast → Standard"))throw new Exception("Changed tier filter");
      C("TierFilter").SelectedItem="Fast 확인";
      if(Grid.Items.Count==0||Grid.Items.Cast<Entry>().Any(x=>x.Tier.Report!="Fast"))throw new Exception("Fast filter");
      C("TierFilter").SelectedIndex=0;
      C("Source").SelectedIndex=2;if(Grid.Items.Count!=0)throw new Exception("Chat filter");
      C("Source").SelectedIndex=0;El<TextBox>("Search").Text="없는이름";if(Grid.Items.Count!=0)throw new Exception("search");
      El<TextBox>("Search").Clear();B("Turns").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
      if(calls||Grid.Items.Count==0)throw new Exception("turns");
    }
  }
  sealed class WidthLimit:IValueConverter{
    readonly double gap;
    public WidthLimit(double g){gap=g;}
    public object Convert(object v,Type t,object p,System.Globalization.CultureInfo c){return Math.Max(90,(double)v-gap);}
    public object ConvertBack(object v,Type t,object p,System.Globalization.CultureInfo c){return Binding.DoNothing;}
  }
}
