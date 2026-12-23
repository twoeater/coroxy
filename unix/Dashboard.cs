using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Coroxy;

sealed partial class Dashboard:Window {
    const string Navy="#11263B",Ink="#1B354D",Muted="#587087",Teal="#006E60",Surface="#F1F5F9";
    readonly string path;
    readonly bool demo=Program.Preview!=null;
    readonly TextBlock head=Text("전체 대화",23,Ink,true),sub=Text("",12,Muted),count=Text("",12,"#AEC3D3"),
        live=Text("",13,"#78E5CD",true),stamp=Text("",11,"#AEC3D3"),bottom=Text("",11,Muted),compression=Text("",13,Teal,true);
    readonly TextBlock[] totals=new TextBlock[5],details=new TextBlock[6],legends=new TextBlock[5];
    readonly StackPanel tree=new(){Spacing=3};
    readonly ListBox list=new(){Background=Brushes.White,BorderThickness=new Thickness(0),Padding=new Thickness(0)};
    readonly TextBox search=new(){Watermark="프로젝트 또는 채팅 검색",FontSize=12,CornerRadius=new CornerRadius(6),MinHeight=35};
    readonly Button turns=Btn("응답별"),calls=Btn("일반 호출"),compacts=Btn("압축"),back=Btn("턴 해제  ×"),drill=Btn("이 턴의 호출 보기"),follow=Btn("최신 순");
    readonly ComboBox period=Pick(132,"보관 기간 전체","오늘","이번 달","1개월 전","2개월 전","3개월 전"),
       source=Pick(109,"전체 제품","Codex","ChatGPT"),
       effort=Pick(116,"전체 강도","max","xhigh","high","medium","low","minimal","none","ultra","persistent","light","standard","extended","heavy","미확인"),
       speed=Pick(121,"전체 속도","Fast","Fast 요청","Fast 확인","Fast → 표준","Standard","Ultrafast","Flex","Batch","Auto","Fast 꺼짐","미확인"),
       state=Pick(129,"모든 상태","진행 중","라우팅 점검","오류·중단","비용 미산정","프록시 관측");
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromMilliseconds(1000)};
    readonly HashSet<string> expanded=new();
    Dictionary<string,string> health=new();
    List<Entry> rows=new();
    bool byCall,byCompact,updating,hold;
    string active="",turn="",picked="",revision="",treeKey="";
    DateTime day;
    static IBrush Paint(string s)=>Brush.Parse(s);
    static TextBlock Text(string s,int size=12,string color=Ink,bool bold=false)=>new(){
        Text=s,FontSize=size,Foreground=Paint(color),FontWeight=bold?FontWeight.SemiBold:FontWeight.Normal,
        TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center
    };
    static Button Btn(string s)=>new(){Content=s,FontSize=12,FontWeight=FontWeight.SemiBold,Foreground=Paint(Ink),
        Padding=new Thickness(13,7),Background=Brushes.White,BorderBrush=Paint("#D5E1EB"),BorderThickness=new Thickness(1),
        MinHeight=34,CornerRadius=new CornerRadius(6),VerticalContentAlignment=VerticalAlignment.Center};
    static ComboBox Pick(int width,params string[] names)=>new(){ItemsSource=names,SelectedIndex=0,MinHeight=34,Width=width,
        Background=Brushes.White,CornerRadius=new CornerRadius(6),FontSize=12,Padding=new Thickness(11,6)};
    static Grid Layout(string columns,string heights)=>new(){ColumnDefinitions=new ColumnDefinitions(columns),RowDefinitions=new RowDefinitions(heights)};
    static void Put(Grid grid,Control child,int col=0,int row=0,int span=1){
        Grid.SetColumn(child,col);Grid.SetRow(child,row);Grid.SetColumnSpan(child,span);grid.Children.Add(child);
    }
    static StackPanel Line(params Control[] controls){
        var stack=new StackPanel{Orientation=Orientation.Horizontal,Spacing=7,VerticalAlignment=VerticalAlignment.Center};
        foreach(var c in controls)stack.Children.Add(c);return stack;
    }
    static Border Panel(Control child,int pad=0)=>new(){Child=child,Padding=new Thickness(pad),Background=Brushes.White,
        BorderBrush=Paint("#DEE7EF"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(9),ClipToBounds=true};
    static void Choose(Button b,bool selected){
        b.Background=selected?Paint("#173D55"):Brushes.White;b.Foreground=selected?Brushes.White:Paint(Ink);
    }
    string Health(string name,string fallback="")=>health.TryGetValue(name,out string v)?v:fallback;

    public Dashboard(){
        Title="Coroxy   ·   응답 모니터";Width=1480;Height=900;MinWidth=1080;MinHeight=680;
        FontFamily=new FontFamily("avares://Coroxy/Assets#Noto Sans KR");Background=Paint(Surface);
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        path=demo?Diagnostics.Demo():Platform.Db;
        var content=Layout("242,*","*");content.Background=Paint(Surface);Content=content;
        var side=Layout("*","62,47,48,32,*,72");side.Margin=new Thickness(18,10,18,16);
        Put(content,new Border{Background=Paint(Navy),Child=side});
        var icon=Text("◉",27,"#68E2C4",true);
        Put(side,Line(icon,Text("COROXY",23,"#FFFFFF",true)));
        search.VerticalAlignment=VerticalAlignment.Center;search.Background=Paint("#EAF1F6");Put(side,search,0,1);
        var all=Btn("전체 대화");all.HorizontalAlignment=HorizontalAlignment.Stretch;all.HorizontalContentAlignment=HorizontalAlignment.Center;
        all.BorderThickness=new Thickness(0);all.Background=Paint("#116E69");all.Foreground=Brushes.White;
        all.Click+=(_,_)=>{active=turn=treeKey="";search.Text="";Render();};Put(side,all,0,2);
        Put(side,count,0,3);Put(side,new ScrollViewer{Content=tree,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled},0,4);
        var footer=new StackPanel{Spacing=5,VerticalAlignment=VerticalAlignment.Bottom};footer.Children.Add(live);footer.Children.Add(stamp);
        footer.Children.Add(Text("보관   "+DateTime.Today.AddMonths(-3).ToString("yyyy.MM")+" – "+DateTime.Today.ToString("yyyy.MM"),11,"#AEC3D3"));
        Put(side,footer,0,5);
        var main=Layout("*","61,147,54,*,182,24");main.Margin=new Thickness(21,14,21,10);Put(content,main,1);
        var hdr=Layout("*,Auto","*");var titles=new StackPanel{Spacing=4,VerticalAlignment=VerticalAlignment.Center};
        titles.Children.Add(head);titles.Children.Add(sub);Put(hdr,titles);var settings=Btn("연결 관리");
        var windowSettings=Btn("창 설정");
        windowSettings.Click+=async (_,_)=>{if(!demo)await TrayDialog.Settings(this,preferences).ShowDialog(this);};
        settings.Click+=(_,_)=>Settings();Put(hdr,Line(period,source,windowSettings,settings),1);Put(main,hdr);
        var cards=Layout("*,*,*,*,*","*");cards.Margin=new Thickness(-4,9,-4,43);
        var names=Overview.Captions;
        for(int i=0;i<5;i++){
            var stack=new StackPanel{Spacing=2,VerticalAlignment=VerticalAlignment.Center};
            stack.Children.Add(Text(names[i],12,Muted,true));totals[i]=Text("—",23,i==4?Teal:Ink,true);
            stack.Children.Add(new Viewbox{Height=35,HorizontalAlignment=HorizontalAlignment.Left,StretchDirection=StretchDirection.DownOnly,Child=totals[i]});
            legends[i]=Text("",11,Muted);stack.Children.Add(legends[i]);
            int index=i;
            Put(cards,TrendWindow.Card(this,stack,names[i],()=>OpenTrend(index)),i);
        }
        Put(main,cards,0,1);
        Put(main,new Border{Child=compression,VerticalAlignment=VerticalAlignment.Bottom,Background=Paint("#E1F3EE"),
            CornerRadius=new CornerRadius(7),Padding=new Thickness(12,7)},0,1);
        var bar=Layout("*,Auto","*");Put(bar,Line(turns,calls,compacts,back));Put(bar,Line(effort,speed,state,follow),1);Put(main,bar,0,2);
        var table=Layout("*","39,*");table.MinWidth=1134;
        Put(table,new Border{Background=Paint("#F6F9FC"),Child=TableRow(null)});
        list.Styles.Add(new Style(x=>x.OfType<ListBoxItem>()){
            Setters={new Setter(PaddingProperty,new Thickness(0)),new Setter(HorizontalContentAlignmentProperty,HorizontalAlignment.Stretch),
            new Setter(ListBoxItem.MinHeightProperty,40d),new Setter(MarginProperty,new Thickness(0))}});
        list.ItemTemplate=new FuncDataTemplate<Entry>((e,_)=>TableRow(e));
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
        Put(table,list,0,1);Put(main,Panel(new ScrollViewer{Content=table,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalScrollBarVisibility=ScrollBarVisibility.Disabled}),0,3);
        var below=Layout("*,Auto","31,23,23,23,23,23");
        for(int i=0;i<6;i++){
            details[i]=Text("",i==0?15:12,i==2||i==5?Teal:i<2?Ink:Muted,i==0||i==2||i==5);Put(below,details[i],0,i,i==0?1:2);
        }
        Put(below,drill,1);var tile=Panel(below,11);tile.Margin=new Thickness(0,10,0,1);Put(main,tile,0,4);Put(main,bottom,0,5);
        turns.Click+=(_,_)=>Switch(false);calls.Click+=(_,_)=>Switch(true);
        compacts.Click+=(_,_)=>Switch(true,true);back.Click+=(_,_)=>{turn="";Switch(true,byCompact);};drill.Click+=(_,_)=>Drill();
        list.DoubleTapped+=(_,_)=>Drill();follow.Click+=(_,_)=>{hold=!hold;Render();};
        list.SelectionChanged+=(_,_)=>{if(!updating&&list.SelectedItem is Entry v){hold=true;picked=v.Id;follow.Content="선택 고정";Details();}};
        foreach(var b in new[]{source,period,effort,speed,state})b.SelectionChanged+=(_,_)=>{if(!updating){turn="";hold=false;Render();}};
        search.TextChanged+=(_,_)=>{turn=active="";hold=false;Render();};
        timer.Tick+=(_,_)=>Tick();
        if(!demo)BindTray();
        Closed+=(_,_)=>timer.Stop();
        if(demo){ShowInTaskbar=false;ShowActivated=false;Position=new PixelPoint(-8000,-8000);}
        Opened+=async (_,_)=>{
            Tick();
            if(!demo){timer.Start();return;}
            await Task.Delay(500);
            using var bitmap=new RenderTargetBitmap(new PixelSize((int)ClientSize.Width,(int)ClientSize.Height));
            bitmap.Render((Control)Content);bitmap.Save(Program.Preview);
            speed.SelectedIndex=3;Switch(true);
            if(list.ItemCount==0||list.Items.Cast<Entry>().Any(e=>e.Tier.Report!="Fast"))Environment.Exit(6);
            Close();
        };
    }
    static Control TableRow(Entry e){
        var grid=Layout("105,72,67,1.3*,1.25*,98,116,68,55,75,56,108,94","*");
        grid.Height=e==null?39:40;
        var fields=e==null?new[]{"시각","상태","구분","채팅 · 턴","모델 표기","추론 강도","속도","입력","출력","소요","TPS","환산 USD","라우팅"}:
          new[]{e.Time,e.Status,e.Source,e.Topic,e.Model,e.EffortText,e.TierText,e.InText,e.OutText,e.Elapsed,e.Tps,e.Cost,e.Route};
        for(int i=0;i<fields.Length;i++){
            string color=e==null?Muted:i==1&&e.State=="live"||i==6&&e.TierKey=="Fast"?Teal:
              i==12&&(e.Mismatch||e.Routed)||i==6&&e.TierText.Contains("→")||i==1&&(e.State=="error"||e.State=="stopped")?"#A94F18":Ink;
            var x=Text(fields[i],12,color,e==null||color==Teal);x.Margin=new Thickness(5,0);
            if(i>=7&&i<=11)x.TextAlignment=TextAlignment.Right;
            if(e!=null)ToolTip.SetTip(x,i==5||i==6?e.ModeDetail:fields[i]);Put(grid,x,i);
        }
        return new Border{Child=grid,BorderThickness=new Thickness(0,0,0,1),BorderBrush=Paint("#EBF0F6")};
    }
    void Switch(bool v,bool compact=false){byCall=v;byCompact=compact;if(!v)turn="";hold=false;Render();}
    void Drill(){
        if(list.SelectedItem is not Entry e||e.Call||e.Children==0)return;
        updating=true;state.SelectedIndex=0;updating=false;turn=e.Id;byCall=true;byCompact=e.Ordinary.Count==0;hold=false;Render();
    }
    TrendWindow chart;
    int chartPeriod;
    async void OpenTrend(int index){
        var query=new TrendQuery(index,head.Text,active,source.SelectedIndex>0?source.SelectedItem as string:null,
            search.Text?.Trim()??"",turn,period.SelectedIndex,effort.SelectedIndex>0?effort.SelectedItem as string:null,
            speed.SelectedIndex>0?speed.SelectedItem as string:null,Modes);
        chart=new TrendWindow(this,query,chartPeriod,rows);
        try{await chart.ShowDialog(this);}
        finally{chartPeriod=chart.Period;chart=null;}
    }
    void Tick(){
        try{
            using var db=new Store(path);health=db.Health();
            if(day!=DateTime.Today||revision!=Health("revision")||rows.Any(x=>x.State=="live")){
                rows=db.All();day=DateTime.Today;revision=Health("revision");Render();
            }
        }catch{if(rows.Count==0)Render();}
        chart?.UpdateRows(rows);
        bool up=Math.Abs(Entry.Now-Entry.L(Health("beat")))<15000;
        live.Text=demo?"●   모의 데이터":!up?"●   수집기 연결 대기":Health("mode")=="user"?"●   사용자 수집기 실행 중":"●   "+Health("mode")+" 실행 중";
        stamp.Text=demo?"화면 검증용 표본":up?"갱신  "+Entry.Local(Entry.L(Health("beat"))).ToString("HH:mm:ss")+"  ·  "+
            (Health("regular")=="ready"?"프록시 준비":"중계 대기"):"연결 관리에서 상태 확인";
    }
    void Sidebar(List<Entry> slice){
        var chats=slice.GroupBy(x=>x.Chat).Select(g=>g.First()).ToList();var groups=chats.GroupBy(x=>x.Group).ToList();
        if(active!=""&&!chats.Any(x=>x.Group==active||x.Chat==active))active="";
        string signature=active+"|"+search.Text+"|"+string.Join("|",chats.Select(x=>x.Chat+x.Label+x.Group+x.Project));
        if(signature==treeKey)return;
        treeKey=signature;tree.Children.Clear();count.Text="프로젝트·폴더 "+groups.Count+"    /    채팅 "+chats.Count;
        head.Text=chats.FirstOrDefault(x=>x.Group==active)?.Project??chats.FirstOrDefault(x=>x.Chat==active)?.Label??"전체 대화";
        if(groups.Count>0&&expanded.Count==0)expanded.Add(groups[0].Key);
        void Node(string label,string key,bool parent){
            var b=Btn("");b.Content=Text(label,parent?13:12,"#E2EFF9",parent);
            b.Padding=new Thickness(parent?6:23,6,3,6);b.BorderThickness=new Thickness(0);
            b.HorizontalAlignment=HorizontalAlignment.Stretch;b.HorizontalContentAlignment=HorizontalAlignment.Left;
            b.Background=key==active?Paint("#276578"):Brushes.Transparent;ToolTip.SetTip(b,label);
            b.Click+=(_,_)=>{
                if(parent&&active==key&&expanded.Contains(key))expanded.Remove(key);
                else if(parent)expanded.Add(key);
                active=key;turn=treeKey="";hold=false;Render();
            };
            tree.Children.Add(b);
        }
        foreach(var g in groups){
            bool open=expanded.Contains(g.Key)||!string.IsNullOrEmpty(search.Text);
            Node((open?"▾  ":"▸  ")+g.First().Project+"   ("+g.Count()+")",g.Key,true);
            if(open)foreach(var c in g)Node(c.Label,c.Chat,false);
        }
    }
    bool Filter(Entry e)=>state.SelectedIndex switch{
        1=>e.State=="live",2=>e.Routed||e.Mismatch||e.Conflict,3=>e.State is "lost" or "error" or "partial" or "stopped",
        4=>!e.Money.HasValue||e.SomeMissing,5=>e.Wire,_=>true
    };
    List<Entry> Modes(List<Entry> scope){
        if(effort.SelectedIndex<=0&&speed.SelectedIndex<=0)return scope;
        string rate=speed.SelectedItem as string;
        var match=scope.Where(e=>(e.Call||e.Children==0)&&(effort.SelectedIndex<=0||e.Effort.Key==effort.SelectedItem as string)&&
          (speed.SelectedIndex<=0||rate==e.TierKey||rate=="Fast 요청"&&e.Tier.Request=="Fast"||
          rate=="Fast 확인"&&e.Tier.Report=="Fast"||rate=="Fast → 표준"&&e.Tier.Request=="Fast"&&e.Tier.Report=="Standard")).ToList();
        var linked=match.Where(x=>x.Call&&x.Parent!=null).ToLookup(x=>x.Parent);
        foreach(var parent in scope.Where(x=>!x.Call&&x.Children>0)){
            var children=linked[parent.Id].ToList();
            if(children.Count!=0)match.Add(parent.Children==children.Count?parent:parent.Subset(children));
        }
        return match;
    }
    void Render(){
        if(updating)return;updating=true;
        try{
            var now=DateTime.Today;int m=period.SelectedIndex;
            var month=new DateTime(now.Year,now.Month,1);
            var from=m==1?now:month.AddMonths(m<=0?-3:2-m);var to=m<3?now.AddDays(1):from.AddMonths(1);
            var term=search.Text?.Trim()??"";
            var slice=Overview.Slice(rows,new DateTimeOffset(from).ToUnixTimeMilliseconds(),
                new DateTimeOffset(to).ToUnixTimeMilliseconds(),source.SelectedIndex>0?source.SelectedItem as string:null,term);
            Sidebar(slice);
            var ctx=Modes(slice.Where(e=>active==""||active==e.Group||active==e.Chat).ToList());
            void Card(int i,string value,string legend){totals[i].Text=value;legends[i].Text=legend;ToolTip.SetTip(legends[i],legend);}
            compression.Text=Overview.Show(ctx,turn,Card);ToolTip.SetTip(compression,compression.Text);
            var display=ctx.Where(e=>e.Call==byCall&&e.Compact==byCompact&&(turn==""||e.Parent==turn)&&Filter(e)).OrderByDescending(x=>x.State=="live").ThenByDescending(x=>x.Order).ToList();
            sub.Text=from.ToString("yyyy.MM.dd")+" – "+to.AddDays(-1).ToString("yyyy.MM.dd")+"    ·    "+display.Count+"건 표시    ·    변경 확인 "+
              ctx.Where(e=>e.Routed).Select(e=>e.Parent??e.Id).Distinct().Count()+"    ·    명칭 불일치 "+ctx.Where(e=>e.Mismatch).Select(e=>e.Parent??e.Id).Distinct().Count();
            Choose(turns,!byCall);Choose(calls,byCall&&!byCompact);Choose(compacts,byCompact);back.IsVisible=turn!="";follow.Content=hold?"선택 고정":"최신 순";
            list.ItemsSource=display;
            var select=(hold?display.FirstOrDefault(e=>e.Id==picked):null)??display.FirstOrDefault();
            if(select!=null){list.SelectedItem=select;if(!hold)list.ScrollIntoView(0);}
            bottom.Text=Overview.Note;
            Details();
        }finally{updating=false;}
    }
    void Details(){
        var e=list.SelectedItem as Entry;
        drill.IsVisible=e!=null&&!e.Call&&e.Children>0;
        if(e==null){
            foreach(var d in details)d.Text="";
            details[0].Text="표시할 기록이 없습니다";
            details[1].Text="연결 관리에서 프록시를 확인하거나 기간과 필터를 변경하세요.";return;
        }
        details[0].Text=e.DetailTitle;
        details[1].Text=e.Basis+"    "+(e.Requested==null&&e.Context!=null?"턴 설정  "+e.Context:"요청  "+(e.Requested??"—"))+"    응답 표기  "+(e.Actual??"—")+"    라우팅  "+e.Route;
        details[2].Text=e.ModeDetail;
        details[3].Text=e.Timing;
        details[4].Text=e.Usage;
        details[5].Text=e.CompressionText;
        foreach(var d in details)ToolTip.SetTip(d,d.Text);
    }
    async void Settings(){
        if(demo)return;
        var w=new Window{Title="Coroxy   ·   연결 관리",Width=552,SizeToContent=SizeToContent.Height,CanResize=false,FontFamily=FontFamily,
            Background=Paint(Surface),WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var stack=new StackPanel{Margin=new Thickness(22),Spacing=9};w.Content=stack;
        var header=Text("",17,Ink,true);var info=Text("",12,Muted);var msg=Text("",13,Teal,true);msg.TextWrapping=TextWrapping.Wrap;
        void Update(){
            header.Text="Coroxy 2.2.4   ·   "+(Platform.Ready()?"프록시 준비됨":"프록시 연결 대기");
            info.Text="자동 실행 "+(Platform.Enabled?"켜짐":"꺼짐")+"    ·    "+Platform.Forward+"    ·    "+Health("mode","—")+
                "\n최근 Codex "+Entry.At(Entry.L(Health("callLast")))+"    ·    일반 채팅 "+Entry.At(Entry.L(Health("chatLast")));
            if(Entry.Quota(health)!="")info.Text+="\n"+Entry.Quota(health);
        }
        stack.Children.Add(header);stack.Children.Add(info);
        var help=Text("프록시로 앱을 실행하기 전에 기존 창을 모두 종료하세요. 인증서 신뢰는 직접 선택할 수 있습니다. Codex CLI 전용 명령은 시스템 신뢰 설정을 변경하지 않습니다.",13,Muted);
        help.TextWrapping=TextWrapping.Wrap;stack.Children.Add(help);
        void Command(string name,Action action,string ok){
            var b=Btn(name);b.HorizontalAlignment=HorizontalAlignment.Stretch;
            b.Click+=async (_,_)=>{
                stack.IsEnabled=false;
                try{await Task.Run(action);msg.Foreground=Paint(Teal);msg.Text=ok;Update();}
                catch(Exception e){msg.Foreground=Paint("#A64713");msg.Text=e is IOException?e.Message:"실행 환경과 파일 권한을 확인하세요.";}
                finally{stack.IsEnabled=true;}
            };stack.Children.Add(b);
        }
        Command("수집기 시작",Platform.Ensure,"수집기 시작을 요청했습니다.");
        Command("로그인 자동 실행 전환",Platform.ServiceToggle,"다음 로그인부터 적용됩니다.");
        Command("ChatGPT · Codex 앱을 프록시로 실행",Platform.LaunchDesktop,"앱 실행을 요청했습니다. 응답 후 최근 시각을 확인하세요.");
        Command("이 계정의 공개 인증서 열기",Platform.OpenCert,"인증서 경로  "+Platform.Cert);
        var cli=new TextBox{Text="\""+Platform.Executable+"\" --codex",IsReadOnly=true,FontSize=12};
        stack.Children.Add(Text("터미널에서 Codex 실행",12,Muted,true));stack.Children.Add(cli);stack.Children.Add(msg);
        try{Update();}catch{msg.Text="연결 상태를 읽지 못했습니다.";}
        await w.ShowDialog(this);
    }
}
