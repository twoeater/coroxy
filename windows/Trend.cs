using System;
using System.Collections.Generic;
using System.Linq;

namespace Coroxy {
  // The chart owns its time range. Project, chat, product, search and mode
  // filters have the same meaning as on the five overview cards.
  sealed class TrendQuery {
    public readonly int Metric;
    public readonly string Scope;
    readonly string group,source,search,turn;
    readonly Func<List<Entry>,List<Entry>> modes;
    readonly long monthEnd;

    public TrendQuery(int metric,string title,string group,string source,string search,string turn,
                      int month,string effort,string tier,Func<List<Entry>,List<Entry>> modes){
      Metric=metric;this.group=group;this.source=source;this.search=search;this.turn=turn;this.modes=modes;
      Scope=String.Join("   ·   ",new[]{title,source,turn==""?null:"선택한 턴",effort,tier,
        search.Length==0?null:"검색 "+search}.Where(x=>!String.IsNullOrEmpty(x)));
      if(month>2){
        var today=DateTime.Today;
        monthEnd=new DateTimeOffset(new DateTime(today.Year,today.Month,1).AddMonths(3-month)).ToUnixTimeMilliseconds();
      }
    }
    public long End(long now){return monthEnd>0?monthEnd:now+1;}
    public TrendSeries Read(List<Entry> rows,int range,long end){
      var times=TrendSeries.Boundaries(range,end);
      var slice=Overview.Slice(rows,times[0],end,source,search);
      if(group!="")slice.RemoveAll(x=>x.Chat!=group&&x.Group!=group);
      var selected=modes(slice).Where(x=>Overview.InTurn(x,turn)&&!x.Compact&&x.Call==(Metric!=0)).ToList();
      return new TrendSeries(Metric,range,times,selected);
    }
  }

  sealed class TrendSeries {
    public static readonly string[] Periods={"1시간","6시간","12시간","1일","1주","1개월","3개월"};
    static readonly int[] Minutes={60,360,720,1440,10080};
    static readonly int[] Steps={1,5,10,15,120,1440,1440};
    static readonly string[] Units={"턴","건","토큰","TPS","USD"};
    public readonly int Metric,Range;
    public readonly long[] Times;
    public readonly Overview.Figure[] Points;
    public readonly Overview.Figure Total;
    public readonly bool Empty;
    public readonly double TickSize;
    public readonly int Ticks;

    // Exact half-open range [from,end). Keep bins on local clock boundaries,
    // with partial bins at either end. Calendar days may span 23 or 25 hours.
    public static long[] Boundaries(int range,long end){
      var local=Entry.Local(end);
      var edges=new List<long>{end};
      long from;
      if(range<Minutes.Length){
        from=end-Minutes[range]*60000L;
        long step=Steps[range]*60000L;
        long last=end-(local.TimeOfDay.Ticks/TimeSpan.TicksPerMillisecond)%step;
        for(long v=last==end?last-step:last;v>from;v-=step)edges.Add(v);
      }else{
        var start=local.AddMonths(range==5?-1:-3);
        from=new DateTimeOffset(start).ToUnixTimeMilliseconds();
        for(var day=local.Date;day>start;day=day.AddDays(-1)){
          long v=new DateTimeOffset(day).ToUnixTimeMilliseconds();
          if(v>from&&v<edges[edges.Count-1])edges.Add(v);
        }
      }
      edges.Add(from);edges.Reverse();
      return edges.ToArray();
    }
    public TrendSeries(int metric,int range,long[] times,List<Entry> selected){
      Metric=metric;Range=range;Times=times;
      var bins=new List<Entry>[times.Length-1];
      foreach(var row in selected){
        int i=Array.BinarySearch(times,row.Order);
        if(i<0)i=~i-1;
        if(i<0||i>=bins.Length)continue;
        if(bins[i]==null)bins[i]=new List<Entry>();
        bins[i].Add(row);
      }
      Total=Measure(selected);
      Points=bins.Select(bin=>bin==null?null:Measure(bin)).ToArray();
      Empty=selected.Count==0;
      double peak=Points.Where(x=>x!=null&&x.Number.HasValue).Select(x=>x.Number.Value).DefaultIfEmpty(0).Max();
      if(peak<=0)peak=metric==4?0.01:1;
      double power=Math.Pow(10,Math.Floor(Math.Log10(peak/4)));
      double step=new[]{1,2,2.5,5,10,20}.First(x=>x*power>=peak/4)*power;
      TickSize=metric<3?Math.Max(1,Math.Ceiling(step)):step;
      Ticks=Math.Max(2,(int)Math.Ceiling(peak/TickSize));
    }
    Overview.Figure Measure(List<Entry> rows){
      // In particular, never average per-call or per-bin TPS values.
      var totals=Metric==0?null:new CallTotals(rows);
      var figure=Overview.Measure(Metric,rows,totals);
      if(Metric==2&&totals.WithOutput<totals.Count)
        return new Overview.Figure(figure.Number,figure.Text,"출력 확인 "+totals.WithOutput+" / "+totals.Count+"건");
      return figure;
    }
    public string Unit{get{return Units[Metric];}}
    public string Interval{get{
      int minutes=Steps[Range];
      return (minutes==1440?"1일":minutes>=60?minutes/60+"시간":minutes+"분")+" 단위";
    }}
    public string Dates{get{
      var a=Entry.Local(Times[0]);var b=Entry.Local(Times[Times.Length-1]);
      return a.ToString("yyyy.MM.dd HH:mm")+"  –  "+b.ToString(a.Date==b.Date?"HH:mm":a.Year==b.Year?"MM.dd HH:mm":"yyyy.MM.dd HH:mm");
    }}
    public string AxisTime(int i){
      return Entry.Local(Times[i]).ToString(Range>=5?"MM.dd":Range>=3?"MM.dd HH:mm":"HH:mm");
    }
    public string AxisValue(int i){
      double v=TickSize*i;
      if(v==0)return "0";
      if(v>=1000000)return (v/1000000).ToString("0.##",Entry.C)+"M";
      if(v>=10000)return (v/1000).ToString("0.##",Entry.C)+"k";
      return v.ToString("#,0.########",Entry.C);
    }
    public string TimeAt(int i){
      var a=Entry.Local(Times[i]);var b=Entry.Local(Times[i+1]);
      if(Range>=5&&a==a.Date&&b==a.Date.AddDays(1))return a.ToString("yyyy.MM.dd");
      string fmt=Times[i+1]-Times[i]<1000?"HH:mm:ss.fff":a.Second+b.Second==0?"HH:mm":"HH:mm:ss";
      return a.ToString("MM.dd "+fmt)+"  –  "+b.ToString(a.Date==b.Date?fmt:"MM.dd "+fmt);
    }
    public string ValueAt(int i){
      var p=Points[i];
      if(p==null)return Metric<2?"0 "+Unit:"기록 없음";
      if(!p.Number.HasValue)return Metric==4?"비용 미산정":"미측정";
      return p.Text+" "+Unit;
    }
    public string DetailAt(int i){
      return Points[i]==null?(Metric==0?"응답 턴 없음":"일반 호출 없음"):Points[i].Legend;
    }
    public int IndexAt(double fraction){
      return Math.Max(0,Math.Min(Points.Length-1,(int)(fraction*Points.Length)));
    }
  }
}
