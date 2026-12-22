using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Coroxy {
  sealed partial class TrendWindow {
    static void Check(bool ok,string reason){if(!ok)throw new Exception(reason);}
    static Entry Sample(long time,int n){
      var row=new string[43];
      row[0]="call"+n;row[1]="turn";row[2]="chat";row[3]="call";row[4]="done";
      row[5]=time.ToString();row[6]=(time+750).ToString();
      row[9]="example";row[11]=(2000+n*12).ToString();row[12]=(70+n*19%381).ToString();
      row[16]="1";row[18]=(n*.000173).ToString(Entry.C);
      row[20]="Codex";row[21]="개발 도구";row[22]="group";row[23]="집계 확인";
      row[29]=n%7==0?null:"default";row[32]="2180000";
      return new Entry(row);
    }
    static TrendQuery Query(int i){
      return new TrendQuery(i,"개발 도구","group","Codex","","",0,"high","Fast",v=>v);
    }
    static void Ranges(){
      var when=new DateTime(2024,3,31,10,27,23,DateTimeKind.Local);
      long until=new DateTimeOffset(when).ToUnixTimeMilliseconds();
      for(int r=0;r<7;r++){
        var t=TrendSeries.Boundaries(r,until);
        var start=r<5?until-new[]{1,6,12,24,168}[r]*3600000L:
          new DateTimeOffset(when.AddMonths(r==5?-1:-3)).ToUnixTimeMilliseconds();
        Check(t[0]==start&&t.Last()==until&&t.SequenceEqual(t.Distinct().OrderBy(x=>x)),"range "+r);
        var rows=new List<Entry>{Sample(start-1,1),Sample(start,2),Sample(t[1],3),Sample(until-1,4),Sample(until,5)};
        var s=Query(1).Read(rows,r,until);
        Check(s.Total.Number==3&&s.Points[0].Number==1&&s.Points[1].Number==1&&s.Points.Last().Number==1,"exclusive bounds");
        Check(s.IndexAt(0)==0&&s.IndexAt(1)==s.Points.Length-1,"edge mapping");
      }
      var a=Sample(until-4000,1);a.EngineUs=null;a.Money=null;a.Predicted=null;
      var b=Sample(until-60500,2);b.Output=0;b.Finish=b.Start;b.Start=0;
      var c=Sample(until-120500,3);c.Conflict=true;
      var d=Sample(until-60500,4);d.Chat=d.Group="other";
      var set=new List<Entry>{a,b,c,d};
      var speed=Query(3).Read(set,0,until);
      Check(speed.Total.Number==0&&speed.Points.Last().Number==null&&speed.Points[0]==null,"zero vs missing vs empty");
      Check(speed.Points.Count(p=>p!=null)==3&&speed.Total.Legend=="측정 1 / 3건","scope, finish-only timestamp and conflict");
      Check(Query(4).Read(set,0,until).Total.Text.EndsWith(" +"),"unpriced entries");
      Check(Query(2).Read(new List<Entry>(),0,until).Empty,"empty dataset");
      Console.WriteLine("PASS seven time ranges, leap day, scope, zero vs missing, boundaries");
    }
    static void Snapshot(TrendWindow chart,string file,int w,int h){
      var root=(Border)chart.Content;
      root.Background=chart.Background;
      root.Measure(new Size(w,h));root.Arrange(new Rect(0,0,w,h));root.UpdateLayout();
      var bitmap=new RenderTargetBitmap(w,h,96,96,PixelFormats.Pbgra32);
      bitmap.Render(root);
      var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));
      using(var stream=File.Create(file))png.Save(stream);
    }
    static void Press(Window owner,TrendWindow chart,Key key){
      var e=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(owner),0,key){
        RoutedEvent=Keyboard.PreviewKeyDownEvent};
      chart.RaiseEvent(e);
      Check(e.Handled,"keyboard "+key);
    }
    static void Exercise(Window owner,string directory){
      long now=Entry.Now;
      var samples=new List<Entry>();
      for(int i=0;i<420;i++)if(i%23!=5)samples.Add(Sample(now-10000-i*59000L,i));
      var turn=Sample(now-10000,0);turn.Call=false;turn.Id="turn";samples.Add(turn);
      for(int k=0;k<5;k++){
        TrendWindow chart=null;
        var card=Card(owner,new StackPanel(),Overview.Captions[k],()=>chart=new TrendWindow(owner,Query(k),0,samples));
        card.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(chart!=null&&chart.Owner==owner,"open from card");
        var root=(Border)chart.Content;root.Measure(new Size(914,516));root.Arrange(new Rect(0,0,914,516));root.UpdateLayout();
        chart.Draw();
        for(int r=0;r<7;r++){
          chart.periods[r].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
          Check(chart.Period==r&&chart.data.Range==r,"range button");
          foreach(double fraction in new[]{0,.35,1}){
            chart.PointAt(new Point(chart.left+chart.width*fraction,chart.top+15));
            int i=chart.data.IndexAt(fraction);
            Check(chart.hovered==i&&chart.overlay.Children.Count>=2,"hover selection");
            var tip=chart.overlay.Children.OfType<Border>().Single();
            var lines=((StackPanel)tip.Child).Children.Cast<TextBlock>().Select(item=>item.Text).ToList();
            Check(lines[0]==chart.data.TimeAt(i)&&lines[1]==chart.data.ValueAt(i),"tooltip contents");
            Check(Canvas.GetLeft(tip)>=0&&Canvas.GetLeft(tip)+tip.DesiredSize.Width<=chart.plot.ActualWidth,"tooltip bounds");
          }
          Press(owner,chart,Key.Left);
          Check(chart.hovered==chart.data.Points.Length-2,"previous interval");
          Press(owner,chart,Key.Right);
          Check(chart.hovered==chart.data.Points.Length-1,"next interval");
          chart.PointAt(new Point(0,0));
          Check(chart.hovered==-1&&chart.overlay.Children.Count==0,"hover cleared");
          if(directory!=null&&((k==2&&r==1)||(k==3&&r==0)||(k==4&&r==6))){
            chart.PointAt(new Point(chart.left+chart.width*(k==4?0.996:0.63),chart.top+20));
            Snapshot(chart,Path.Combine(directory,"Coroxy-Chart-"+k+".png"),k==4?688:914,k==4?392:516);
          }
        }
        chart.UpdateRows(new List<Entry>());
        Check(chart.data.Empty,"live invalidation");
        bool closed=false;chart.Closed+=delegate{closed=true;};
        Press(owner,chart,Key.Escape);
        Check(closed,"escape");
      }
      Console.WriteLine("PASS 35 metric and period combinations, hover, keyboard navigation, Esc and redraw");
    }
    [STAThread] public static int Main(string[] args){
      try{
        Ranges();
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        Window owner;
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))owner=(Window)XamlReader.Load(stream);
        owner.ShowInTaskbar=owner.ShowActivated=false;owner.Opacity=0;
        owner.WindowStartupLocation=WindowStartupLocation.Manual;owner.Left=-8000;owner.Top=-8000;owner.Show();
        Exercise(owner,args.Length>0?args[0]:null);
        owner.Close();app.Shutdown();
        return 0;
      }catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
  }
}
