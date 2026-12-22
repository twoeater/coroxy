using System;
using System.Collections.Generic;
using System.Linq;
#if COROXY_UNIX
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Element=Avalonia.Controls.Control;
using Weight=Avalonia.Media.FontWeight;
#else
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Element=System.Windows.FrameworkElement;
using Weight=System.Windows.FontWeights;
#endif

namespace Coroxy {
  // Native WPF and Avalonia controls, sharing the same layout and hit testing.
  sealed partial class TrendWindow:Window {
    const string Ink="#112C43",Muted="#557087",Teal="#007766",Sea="#209C8B",Pale="#DFE9F0";
    readonly TrendQuery query;
    readonly Button[] periods=new Button[TrendSeries.Periods.Length];
    readonly TextBlock amount=Label("",28,Ink,true),details=Label("",12,Muted,false);
    readonly TextBlock dates=Label("",13,Ink,true),resolution=Label("",12,Muted,false);
    readonly Canvas plot=new Canvas{Background=Brushes.White,ClipToBounds=true};
    readonly Canvas overlay=new Canvas{IsHitTestVisible=false};
    List<Entry> rows;
    TrendSeries data;
    long end;
    double left,top,width,height,pitch;
    int hovered=-1;
    public int Period{get;private set;}

    static SolidColorBrush Paint(string hex){
#if COROXY_UNIX
      return new SolidColorBrush(Color.Parse(hex));
#else
      var result=(SolidColorBrush)new BrushConverter().ConvertFromString(hex);
      result.Freeze();return result;
#endif
    }
    static TextBlock Label(string text,int size,string color,bool bold){
      return new TextBlock{Text=text,FontSize=size,Foreground=Paint(color),FontWeight=bold?Weight.SemiBold:Weight.Normal,
        TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center};
    }
    static Button ActionButton(Window owner,string label){
      var b=new Button{Background=Brushes.White,BorderBrush=Paint(Pale),BorderThickness=new Thickness(1),
        FontSize=12,FontWeight=Weight.SemiBold,Foreground=Paint(Ink),VerticalContentAlignment=VerticalAlignment.Center,
        HorizontalContentAlignment=HorizontalAlignment.Center};
      AutomationProperties.SetName(b,label);
#if COROXY_UNIX
      b.CornerRadius=new CornerRadius(7);b.Cursor=new Cursor(StandardCursorType.Hand);
#else
      b.Style=(Style)owner.Resources[typeof(Button)];
#endif
      return b;
    }
    static Canvas Mark(){
      var c=new Canvas{Width=16,Height=16,IsHitTestVisible=false,HorizontalAlignment=HorizontalAlignment.Right,
        VerticalAlignment=VerticalAlignment.Top};
      for(int i=0;i<3;i++){
        int h=i==0?7:i==1?13:10;
        Place(c,new Rectangle{Width=3,Height=h,RadiusX=1,RadiusY=1,Fill=Paint(Sea)},i*5+1,15-h);
      }
      return c;
    }
    public static Button Card(Window owner,StackPanel body,string name,Action open){
      var b=ActionButton(owner,name+" 그래프 열기");
      b.HorizontalContentAlignment=HorizontalAlignment.Stretch;b.HorizontalAlignment=HorizontalAlignment.Stretch;
      b.VerticalAlignment=VerticalAlignment.Stretch;b.Padding=new Thickness(12,9,12,9);b.Margin=new Thickness(4,0,4,0);
      var content=new Grid();
      if(body.Children.Count>0)((Element)body.Children[0]).Margin=new Thickness(0,0,20,0);
      content.Children.Add(body);content.Children.Add(Mark());b.Content=content;
      b.Click+=delegate{open();};
#if COROXY_UNIX
      ToolTip.SetTip(b,name+" 그래프 열기");
#else
      b.ToolTip=name+" 그래프 열기";
#endif
      return b;
    }
    static Grid Rows(params GridLength[] sizes){
      var grid=new Grid();
      foreach(var size in sizes)grid.RowDefinitions.Add(new RowDefinition{Height=size});
      return grid;
    }
    static void Add(Grid grid,Element child,int row){
      Grid.SetRow(child,row);grid.Children.Add(child);
    }
    static Grid Pair(Element item,Element side){
      var g=new Grid();
      g.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
      g.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
      Grid.SetColumn(side,1);g.Children.Add(item);g.Children.Add(side);
      return g;
    }
    static StackPanel Stack(TextBlock a,TextBlock b,bool right){
      var s=new StackPanel{VerticalAlignment=VerticalAlignment.Center};
      b.Margin=new Thickness(0,4,0,0);
      if(right)a.TextAlignment=b.TextAlignment=TextAlignment.Right;
      s.Children.Add(a);s.Children.Add(b);return s;
    }

    public TrendWindow(Window owner,TrendQuery query,int period,List<Entry> rows){
      this.query=query;Period=period;
      string name=Overview.Captions[query.Metric];
      Title="Coroxy   ·   "+name+" 그래프";WindowStartupLocation=WindowStartupLocation.CenterOwner;
      Width=928;Height=560;MinWidth=704;MinHeight=434;ShowInTaskbar=false;
      FontFamily=owner.FontFamily;Background=Paint("#F2F6FA");
      var star=new GridLength(1,GridUnitType.Star);
      var root=Rows(GridLength.Auto,star,GridLength.Auto);
      Content=new Border{Background=Background,Padding=new Thickness(23,20,23,16),Child=root};
      var subtitle=Label(query.Scope,12,Muted,false);
      var title=Stack(Label(name,21,Ink,true),subtitle,false);title.Margin=new Thickness(0,0,12,0);
      var strip=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
      for(int i=0;i<periods.Length;i++){
        int index=i;string label=TrendSeries.Periods[i];
        var b=periods[i]=ActionButton(owner,label);
        b.Content=label;b.Padding=new Thickness(8,6,8,6);b.Margin=new Thickness(4,0,0,0);
        b.MinWidth=56;b.MinHeight=34;b.Click+=delegate{SelectPeriod(index);};
        strip.Children.Add(b);
      }
      Add(root,Pair(title,strip),0);
      var inner=Rows(GridLength.Auto,star);
      dates.MinWidth=282;
      Add(inner,Pair(Stack(amount,details,false),Stack(dates,resolution,true)),0);
      plot.Margin=new Thickness(0,12,0,0);
      Add(inner,plot,1);
      var panel=new Border{Background=Brushes.White,BorderBrush=Paint(Pale),BorderThickness=new Thickness(1),
        CornerRadius=new CornerRadius(11),Margin=new Thickness(0,18,0,12),Padding=new Thickness(20,15,20,12),Child=inner};
      Add(root,panel,1);
      string note=query.Metric==3?"출력 토큰 합계 ÷ 엔진 처리 시간 합계  ·  미측정 구간은 비워 둡니다":
        query.Metric==4?"≈ 추정 비용 포함   ·   + 비용 미산정 호출 제외":"시작 시각 기준  ·  시작 시각이 없으면 종료 시각을 사용합니다";
      Add(root,Pair(Label(note,11,Muted,false),Label("마우스 또는 ← → 키로 구간 확인",11,Teal,true)),2);
#if COROXY_UNIX
      CanMinimize=false;Icon=owner.Icon;
      ToolTip.SetTip(subtitle,query.Scope);
      plot.PointerMoved+=(_,e)=>PointAt(e.GetPosition(plot));
      plot.PointerExited+=delegate{Highlight(-1);};
#else
      Owner=owner;subtitle.ToolTip=query.Scope;
      plot.MouseMove+=(o,e)=>PointAt(e.GetPosition(plot));
      plot.MouseLeave+=delegate{Highlight(-1);};
#endif
      plot.SizeChanged+=delegate{Draw();};
#if COROXY_UNIX
      KeyDown+=(o,e)=>{
#else
      PreviewKeyDown+=(o,e)=>{
#endif
        if(e.Key==Key.Escape){e.Handled=true;Close();return;}
        if(e.Key!=Key.Left&&e.Key!=Key.Right)return;
        e.Handled=true;
        int last=data.Points.Length-1;
        Highlight(hovered<0?(e.Key==Key.Left?last:0):Math.Max(0,Math.Min(last,hovered+(e.Key==Key.Left?-1:1))));
      };
      UpdateRows(rows);
    }
    void SelectPeriod(int index){
      if(Period==index)return;
      Period=index;hovered=-1;
      RefreshSeries(query.End(Entry.Now));
    }
    public void UpdateRows(List<Entry> current){
      long next=query.End(Entry.Now);
      if(rows==current&&end/60000==next/60000)return;
      rows=current;RefreshSeries(next);
    }
    void RefreshSeries(long until){
      end=until;data=query.Read(rows,Period,end);
      for(int i=0;i<periods.Length;i++){
        var b=periods[i];bool chosen=Period==i;
        b.Background=Paint(chosen?Ink:"#FFFFFF");b.Foreground=Paint(chosen?"#FFFFFF":Ink);
        b.BorderBrush=Paint(chosen?Ink:"#D4E0EA");
      }
      amount.Text=data.Total.Text+(data.Total.Number.HasValue?" "+data.Unit:"");
      details.Text=data.Total.Legend;
      dates.Text=data.Dates;
      resolution.Text=data.Interval+"   ·   "+(query.Metric==3?"엔진 시간 가중 평균":"구간별 합계");
      Draw();
    }
    static void Place(Canvas canvas,Element item,double x,double y){
      Canvas.SetLeft(item,x);Canvas.SetTop(item,y);canvas.Children.Add(item);
    }
    static void Segment(Canvas canvas,double x1,double y1,double x2,double y2,string color,double thickness){
      var line=new Line{Stroke=Paint(color),StrokeThickness=thickness};
#if COROXY_UNIX
      line.StartPoint=new Point(x1,y1);line.EndPoint=new Point(x2,y2);
#else
      line.X1=x1;line.Y1=y1;line.X2=x2;line.Y2=y2;
#endif
      canvas.Children.Add(line);
    }
    static void Dot(Canvas canvas,double x,double y,double radius,string color){
      Place(canvas,new Ellipse{Width=radius*2,Height=radius*2,Fill=Paint(color)},x-radius,y-radius);
    }
    double X(int i){return left+(i+.5)*pitch;}
    double Y(double n){return top+height*(1-n/(data.TickSize*data.Ticks));}
    void Draw(){
#if COROXY_UNIX
      double w=plot.Bounds.Width,h=plot.Bounds.Height;
#else
      double w=plot.ActualWidth,h=plot.ActualHeight;
#endif
      if(data==null||w<240||h<90)return;
      plot.Children.Clear();overlay.Children.Clear();
      left=70;top=16;width=w-left-12;height=h-top-39;pitch=width/data.Points.Length;
      bool values=data.Total.Number.HasValue&&!data.Empty;
      for(int i=0;i<=data.Ticks;i++){
        double y=Y(i*data.TickSize);
        Segment(plot,left,y,left+width,y,i==0?"#B8CBD8":"#E4EDF3",1);
        if(!values)continue;
        var label=Label(data.AxisValue(i),11,Muted,false);
        label.Width=left-9;label.TextAlignment=TextAlignment.Right;
        Place(plot,label,0,y-8);
      }
      int count=data.Points.Length;
      int labels=Math.Min(6,(int)(width/(data.Range==3||data.Range==4?104:77)));
      for(int n=0;n<=labels;n++){
        int i=(int)Math.Round(n*(double)count/labels);
        double x=left+i*pitch;
        var label=Label(data.AxisTime(i),11,Muted,false);
        label.Width=98;label.TextAlignment=n==labels?TextAlignment.Right:n==0?TextAlignment.Left:TextAlignment.Center;
        Place(plot,label,x-(n==labels?98:n==0?0:49),top+height+12);
      }
      if(!values){
        string empty=data.Empty?"선택한 기간에 기록이 없습니다.":data.Metric==4?"비용을 산정할 수 있는 호출이 없습니다.":"이 기간에는 측정된 값이 없습니다.";
        var badge=new Border{Background=Brushes.White,Padding=new Thickness(12,8,12,8),Child=Label(empty,14,Muted,true)};
        badge.Measure(new Size(width,height));Place(plot,badge,(w-badge.DesiredSize.Width)/2,top+height/2-16);
      }
      double bar=Math.Max(2,Math.Min(28,pitch*.70));
      for(int i=0;i<count;i++){
        var p=data.Points[i];
        if(p==null||!p.Number.HasValue)continue;
        double x=X(i),y=Y(p.Number.Value);
        if(query.Metric==3){
          var prev=i==0?null:data.Points[i-1];
          if(prev!=null&&prev.Number.HasValue)Segment(plot,X(i-1),Y(prev.Number.Value),x,y,Sea,2.4);
          Dot(plot,x,y,Math.Min(3,pitch*.34),Teal);
        }else if(p.Number.Value==0)Dot(plot,x,y,2,Sea);
        else{
          double size=Math.Max(2,top+height-y);
          Place(plot,new Rectangle{Width=bar,Height=size,RadiusX=2,RadiusY=2,Fill=Paint(Sea)},x-bar/2,top+height-size);
        }
      }
      plot.Children.Add(overlay);
      int index=hovered;hovered=-1;
      if(index>=0)Highlight(Math.Min(index,count-1));
    }
    void PointAt(Point p){
      bool inside=p.X>=left&&p.X<=left+width&&p.Y>=top-8&&p.Y<=top+height+6;
      Highlight(inside&&width>0?data.IndexAt((p.X-left)/width):-1);
    }
    void Highlight(int index){
      if(index==hovered||data==null||width<=0)return;
      overlay.Children.Clear();hovered=index;
      if(index<0||data.Empty)return;
      var p=data.Points[index];
      double x=X(index),y=p!=null&&p.Number.HasValue?Y(p.Number.Value):top+height;
      Segment(overlay,x,top,x,top+height,"#507387",1);
      if(p!=null&&p.Number.HasValue){Dot(overlay,x,y,6,"#FFFFFF");Dot(overlay,x,y,4,Ink);}
      var body=Stack(Label(data.TimeAt(index),12,"#BCD4E3",false),Label(data.ValueAt(index),19,"#74E6C9",true),false);
      var extra=Label(data.DetailAt(index),12,"#FFFFFF",false);extra.Margin=new Thickness(0,4,0,0);body.Children.Add(extra);
      var tip=new Border{Child=body,Background=Paint(Ink),CornerRadius=new CornerRadius(8),Padding=new Thickness(14,11,14,11)};
      tip.Measure(new Size(width*.49,height));
      double tw=tip.DesiredSize.Width,th=tip.DesiredSize.Height;
      double tx=x+tw+16<=left+width?x+14:x-14-tw;
      Place(overlay,tip,Math.Max(0,tx),Math.Max(1,Math.Min(y-th/2,top+height-th)));
    }
  }
}
