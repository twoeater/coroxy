using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices;
using System.Globalization;

namespace Coroxy {
  // Read-only WAL reader using the system SQLite library. All SQL is static.
  sealed class Store : IDisposable {
    IntPtr db;
    readonly bool borrowed;
    const string dll="winsqlite3.dll";
    delegate int Callback(IntPtr extra,int count,IntPtr fields,IntPtr names);
    [DllImport(dll)] static extern int sqlite3_open_v2(byte[] path,out IntPtr db,int flags,IntPtr vfs);
    [DllImport(dll)] static extern int sqlite3_close(IntPtr db);
    [DllImport(dll)] static extern int sqlite3_busy_timeout(IntPtr db,int ms);
    [DllImport(dll)] static extern int sqlite3_exec(IntPtr db,byte[] sql,Callback fn,IntPtr arg,IntPtr err);
#if !COROXY_UNIX
    [DllImport("kernel32",EntryPoint="lstrlenA")]static extern int Length(IntPtr ptr);
#endif
    static byte[] Utf(string text){return Encoding.UTF8.GetBytes(text+"\0");}
    public Store(string path){
      if(sqlite3_open_v2(Utf(path),out db,1,IntPtr.Zero)!=0){Dispose();throw new IOException();}
      sqlite3_busy_timeout(db,180);
    }
    internal Store(IntPtr connection){db=connection;borrowed=true;}
    static string Cell(IntPtr ptr,int n){
      var p=Marshal.ReadIntPtr(ptr,n*IntPtr.Size);
      if(p==IntPtr.Zero)return null;
#if COROXY_UNIX
      return Marshal.PtrToStringUTF8(p);
#else
      int length=Math.Min(Length(p),1024);
      var data=new byte[length];Marshal.Copy(p,data,0,length);return Encoding.UTF8.GetString(data);
#endif
    }
    void Read(string sql,Action<string[]> collect){
      bool failed=false;
      Callback cb=delegate(IntPtr x,int n,IntPtr cols,IntPtr keys){
        try{var row=new string[n];for(int i=0;i<n;i++)row[i]=Cell(cols,i);collect(row);return 0;}
        catch{failed=true;return 1;}
      };
      if(sqlite3_exec(db,Utf(sql),cb,IntPtr.Zero,IntPtr.Zero)!=0||failed)throw new IOException("SQLite read failed");
      GC.KeepAlive(cb);
    }
    public Dictionary<string,string> Health(){
      var h=new Dictionary<string,string>();Read("SELECT k,v FROM health",r=>h[r[0]]=r[1]);return h;
    }
    public List<Entry> All(){
      var items=new List<Entry>();
      // A dashboard may open before the agent upgrades an existing database.
      var columns=new HashSet<string>();
      Read("PRAGMA table_info(presentation)",r=>columns.Add(r[1]));
      var extra="compact engine_us engine_calls ttft_ms item_start item_finish ctx_before ctx_after ctx_limit window_no phase recorded_state".Split(' ');
      Read("SELECT id,parent,chat,kind,state,start,finish,first,requested,actual,routed,inp,out,cache,writes,reason,wire,conflict,cost,heading,app,project,groupkey,label,context,effort_request,effort_report,effort_turn,tier_request,tier_report,tier_turn,"+
        String.Join(",",extra.Select(k=>columns.Contains(k)?k:"NULL"))+" FROM presentation ORDER BY coalesce(start,finish) DESC",r=>items.Add(new Entry(r)));
      var related=items.Where(x=>x.Call && x.Parent!=null).ToLookup(x=>x.Parent);
      foreach(var x in items)if(!x.Call)x.Attach(related[x.Id].ToList());
      return items;
    }
    public void Dispose(){if(db!=IntPtr.Zero&&!borrowed)sqlite3_close(db);db=IntPtr.Zero;}
  }
  // Each total is built from call rows only. The numerator and denominator
  // of throughput must always refer to exactly the same set of responses.
  sealed class CallTotals {
    public readonly int Count,Timed,Measured,Unpriced,Live,WithInput,WithOutput,Observed;
    public readonly long? Input,Output,EngineUs,ElapsedMs;
    public readonly double? Speed,Money,Predicted;
    public CallTotals(IEnumerable<Entry> calls){
      var all=calls.Where(x=>x.Call).ToList();
      Count=all.Count;Live=all.Count(x=>x.State=="live");Observed=all.Count(x=>x.Wire);
      var safe=all.Where(x=>!x.Conflict).ToList();
      WithInput=safe.Count(x=>x.Input.HasValue);WithOutput=safe.Count(x=>x.Output.HasValue);
      Input=Entry.Sum(safe.Select(x=>x.Input));Output=Entry.Sum(safe.Select(x=>x.Output));
      Money=Entry.Costs(safe.Select(x=>x.Money));Predicted=Entry.Costs(safe.Select(x=>x.Predicted));
      Unpriced=Count-safe.Count(x=>x.Money.HasValue);
      var timed=safe.Where(x=>x.Start>0&&x.Finish>=x.Start).ToList();
      Timed=timed.Count;ElapsedMs=Entry.Sum(timed.Select(x=>(long?)x.Duration));
      var measured=safe.Where(x=>x.Speed.HasValue).ToList();
      Measured=measured.Count;EngineUs=Entry.Sum(measured.Select(x=>x.EngineUs));
      if(EngineUs>0)Speed=measured.Sum(x=>(double)x.Output.Value)*1000000/EngineUs.Value;
    }
    public string Tps{get{return Speed.HasValue?Speed.Value.ToString("0.0",Entry.C):"—";}}
    public string Cost{get{return Entry.PriceText(Money,Predicted,Unpriced>0);}}
    public string Summary{get{
      return "압축  "+Entry.Num(Count)+"건"+(Live==0?"":"  ·  진행 중 "+Live)+"     소요  "+Entry.Span(ElapsedMs)+
        (Timed>0&&Timed<Count?" ("+Timed+"건)":"")+"     입력  "+Entry.Num(Input)+(WithInput>0&&WithInput<Count?" +":"")+
        "     출력  "+Entry.Num(Output)+(WithOutput>0&&WithOutput<Count?" +":"")+"     환산  "+Cost;
    }}
  }
  static class Overview {
    public static readonly string[] Captions={"응답 턴","일반 호출","일반 출력 토큰","일반 엔진 TPS","일반 환산 · USD"};
    public const string Note="TPS = 출력 토큰 ÷ 엔진 처리 초   ·   TPS 뒤 * 일부 측정   ·   시각 뒤 * 종료만 확인   ·   — 미측정   ·   ≈ 추정   ·   + 일부 제외";
    public static bool InTurn(Entry e,string turn){return turn==""||turn==(e.Call?e.Parent:e.Id);}
    public static List<Entry> Slice(List<Entry> rows,long from,long until,string source,string search){
      return rows.Where(x=>x.Order>=from&&x.Order<until&&(String.IsNullOrEmpty(source)||x.App==source)&&
        (search==""||(x.Label+" "+x.Project).IndexOf(search,StringComparison.CurrentCultureIgnoreCase)>=0)).ToList();
    }
    public static Figure Measure(int index,List<Entry> turns,CallTotals normal){
      switch(index){
        case 0:return new Figure(turns.Count,Entry.Num(turns.Count),"진행 중 "+turns.Count(x=>x.State=="live")+" · 완료 "+turns.Count(x=>x.State=="done"));
        case 1:return new Figure(normal.Count,Entry.Num(normal.Count),"프록시 관측 "+normal.Observed+"건");
        case 2:return new Figure(normal.Output,Entry.Num(normal.Output),"입력 "+Entry.Num(normal.Input));
        case 3:return new Figure(normal.Speed,normal.Tps,"측정 "+normal.Measured+" / "+normal.Count+"건");
        case 4:return new Figure(normal.Money,normal.Cost,"추정 "+Entry.Cash(normal.Predicted)+" · 제외 "+normal.Unpriced+"건");
        default:throw new ArgumentOutOfRangeException("index");
      }
    }
    public sealed class Figure {
      public readonly double? Number;
      public readonly string Text,Legend;
      public Figure(double? number,string text,string legend){Number=number;Text=text;Legend=legend;}
    }
    public static string Show(List<Entry> scope,string turn,Action<int,string,string> card){
      var calls=scope.Where(x=>x.Call&&InTurn(x,turn)).ToList();
      var turns=scope.Where(x=>!x.Call&&InTurn(x,turn)).ToList();
      var normal=new CallTotals(calls.Where(x=>!x.Compact));
      var compact=new CallTotals(calls.Where(x=>x.Compact));
      for(int i=0;i<Captions.Length;i++){
        var value=Measure(i,turns,normal);
        card(i,value.Text,value.Legend);
      }
      return compact.Summary+"      |      전체 환산  "+Entry.PriceText(Entry.Costs(new[]{normal.Money,compact.Money}),
        Entry.Costs(new[]{normal.Predicted,compact.Predicted}),normal.Unpriced+compact.Unpriced>0);
    }
  }
  // Keep the three sources distinct even if they resolve to the same display name.
  sealed class ModeValue {
    public string Request,Report,Turn,Key,Text;
    public string Detail{get{return "턴 "+(Turn??"—")+"  /  요청 "+(Request??"—")+"  /  응답 "+(Report??"—");}}
    public static string Tier(string s){
      switch(s){
        case "priority":case "fast":return "Fast";
        case "default":case "standard":return "Standard";
        case "ultrafast":return "Ultrafast";
        case "flex":return "Flex";case "batch":return "Batch";
        case "auto":return "Auto";case "off":return "Fast 꺼짐";
        default:return null;
      }
    }
    public ModeValue(string request,string report,string turn){
      Request=request;Report=report;Turn=turn;
      // Live response.created can carry auto until the completed event confirms the tier.
      string confirmed=report=="Auto"?null:report;
      Key=confirmed??request??turn??report??"미확인";
      Text=Key+(confirmed!=null?"":request!=null?" (요청)":turn!=null?" (턴)":"");
      if((request=="Fast"&&confirmed=="Standard")||(request=="Standard"&&confirmed=="Fast"))
        Text=request+" → "+confirmed;
    }
    static string Single(IEnumerable<string> values){
      var v=values.Distinct().Take(2).ToList();
      return v.Count==1?v[0]:"혼합";
    }
    public static ModeValue Combine(IEnumerable<ModeValue> values,string fallback){
      var list=values.ToList();
      var combined=new ModeValue(Single(list.Select(x=>x.Request)),Single(list.Select(x=>x.Report)),
        Single(list.Select(x=>x.Turn??fallback)));
      combined.Key=Single(list.Select(x=>x.Key));
      combined.Text=Single(list.Select(x=>x.Text));
      if(combined.Key!="혼합"&&combined.Text=="혼합")combined.Text=combined.Key+" (일부)";
      return combined;
    }
  }
  public sealed class Entry {
    public string Id,Parent,Chat,Group,Project,App,State,Requested,Actual,Label,Heading,Context;
    public long Start,Finish,First;
    public long? Input,Output,Cached,Reason,EngineUs,EngineCalls,TtftMs,Before,After,Capacity,Window;
    public bool Compact,MissingEnd;
    public string Phase;
    internal CallTotals Compression,Ordinary;
    public double? Money,Predicted;
    public bool Call,Routed,Wire,Conflict,Mismatch,SomeMissing;
    internal ModeValue Effort,Tier;
    public bool BaseRate;
    public string TierKey{get{return Tier.Key;}}
    public string TierText{get{return Tier.Text;}}
    public string EffortText{get{return Effort.Text;}}
    public string ModeDetail{get{return "추론 강도    "+Effort.Detail+"       ·       속도    "+Tier.Detail;}}
    readonly string[] originalTurn;
    public int Children;
    public static readonly CultureInfo C=CultureInfo.InvariantCulture;
    public static long L(string v){long n;return long.TryParse(v,out n)?n:0;}
    static long? N(string v){return v==null?(long?)null:L(v);}
    public static DateTime Local(long v){return DateTimeOffset.FromUnixTimeMilliseconds(v).LocalDateTime;}
    public static long Now{get{return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();}}
    public static string At(long v){return v<=0?"—":Local(v).ToString("MM.dd HH:mm:ss.fff");}
    public static string Num(long? v){return v.HasValue?v.Value.ToString("N0",C):"—";}
    public static string Cash(double? v){return v.HasValue?"$"+v.Value.ToString(v.Value!=0&&v.Value<.0001?"0.########":"0.00####",C):"—";}
    public static string PriceText(double? amount,double? estimate,bool missing){
      return amount.HasValue?(estimate.HasValue?"≈ ":"")+Cash(amount)+(missing?" +":""):"—";
    }
    public static string Span(long? ms){
      if(!ms.HasValue||ms<0)return "—";
      if(ms>=3600000)return (ms/3600000)+"시간 "+(ms/60000%60)+"분 "+(ms/1000%60)+"초";
      return ms>=60000?(ms/60000)+"분 "+(ms.Value%60000/1000.0).ToString("0.#",C)+"초":(ms.Value/1000.0).ToString("0.00",C)+"초";
    }
    public static string Quota(Dictionary<string,string> health){
      var parts=new List<string>();
      foreach(string k in new[]{"primary","secondary"}){
        string pct,minutes,reset;
        if(!health.TryGetValue(k+"Pct",out pct))continue;
        health.TryGetValue(k+"Minutes",out minutes);health.TryGetValue(k+"Reset",out reset);
        long m=L(minutes),r=L(reset);
        parts.Add((m==0?"":m%1440==0?m/1440+"일 ":m%60==0?m/60+"시간 ":m+"분 ")+
          (L(pct)/100.0).ToString("0.##",C)+"% 사용"+(r>0&&r<253402214400L?" · 초기화 "+Local(r*1000).ToString("MM.dd HH:mm"):""));
      }
      return parts.Count==0?"":"Codex 한도    "+String.Join("    /    ",parts);
    }
    public static string Short(string id){return id==null?"":id.Substring(0,Math.Min(6,id.Length)).ToUpperInvariant();}
    public Entry(string[] r){
      Id=r[0];Parent=r[1];Chat=r[2];Call=r[3]=="call";State=r[4];Start=L(r[5]);Finish=L(r[6]);First=L(r[7]);
      Requested=r[8];Actual=r[9];Routed=r[10]=="1";Input=N(r[11]);Output=N(r[12]);Cached=N(r[13]);Reason=N(r[15]);
      Wire=r[16]=="1";Conflict=r[17]=="1";Heading=r[19];App=r[20];Project=r[21];Group=r[22];Label=r[23]??("대화 "+Short(Chat));
      Context=r[24];
      if(!Call)originalTurn=r;
      Effort=new ModeValue(r[25],r[26],r[27]);
      Tier=new ModeValue(ModeValue.Tier(r[28]),ModeValue.Tier(r[29]),ModeValue.Tier(r[30]));
      if(r.Length>=42){
        Compact=Call&&r[31]=="1";EngineUs=N(r[32]);EngineCalls=N(r[33]);TtftMs=N(r[34]);
        if(Compact&&L(r[35])>0&&L(r[36])>=L(r[35])){Start=L(r[35]);Finish=L(r[36]);}
        Before=N(r[37]);After=N(r[38]);Capacity=N(r[39]);Window=N(r[40]);Phase=r[41];
        MissingEnd=State=="lost"&&r.Length>42&&r[42]=="live";
      }
      double d;
      if(double.TryParse(r[18],NumberStyles.Float,C,out d)&&!Conflict){
        Money=d;
        BaseRate=Tier.Key=="미확인"||Tier.Key=="Auto"||Tier.Key=="Fast 꺼짐";
        if(Actual==null||Tier.Report==null||Tier.Report=="Auto"||Tier.Report=="Fast 꺼짐")Predicted=d;
      }
      Mismatch=Requested!=null&&Actual!=null&&Requested!=Actual;
    }
    public static long? Sum(IEnumerable<long?> values){
      var v=values.Where(x=>x.HasValue).ToList();return v.Count>0?v.Sum():(long?)null;
    }
    public static double? Costs(IEnumerable<double?> values){
      var v=values.Where(x=>x.HasValue).ToList();return v.Count>0?v.Sum():(double?)null;
    }
    static string Models(IEnumerable<string> v){
      var names=v.Where(x=>x!=null).Distinct().ToList();return names.Count==0?null:string.Join(", ",names);
    }
    public Entry Subset(List<Entry> linked){
      var item=new Entry(originalTurn);item.Attach(linked);return item;
    }
    public void Attach(List<Entry> linked){
      Children=linked.Count;
      if(Children==0)return;
      Compression=new CallTotals(linked.Where(x=>x.Compact));
      linked=linked.Where(x=>!x.Compact).ToList();
      Ordinary=new CallTotals(linked);
      EngineUs=Ordinary.EngineUs;
      if(linked.Count==0)return;
      var safe=linked.Where(x=>!x.Conflict).ToList();
      Effort=ModeValue.Combine(linked.Select(x=>x.Effort),Effort.Turn);
      Tier=ModeValue.Combine(linked.Select(x=>x.Tier),Tier.Turn);
      BaseRate=safe.Any(x=>x.BaseRate);
      Conflict|=linked.Any(x=>x.Conflict);Routed|=linked.Any(x=>x.Routed);Mismatch|=linked.Any(x=>x.Mismatch);
      Requested=Requested??Models(linked.Select(x=>x.Requested));
      Context=Context??Models(linked.Select(x=>x.Context));
      Actual=Actual??Models(linked.Select(x=>x.Actual));
      Wire|=linked.Any(x=>x.Wire);Money=Costs(safe.Select(x=>x.Money));Predicted=Costs(safe.Select(x=>x.Predicted));
      SomeMissing=linked.Any(x=>!x.Money.HasValue);
      Input=Sum(safe.Select(x=>x.Input));Output=Sum(safe.Select(x=>x.Output));
      Cached=Sum(safe.Select(x=>x.Cached));Reason=Sum(safe.Select(x=>x.Reason));
      if(First==0)First=linked.Where(x=>x.First>0).Select(x=>x.First).DefaultIfEmpty(0).Min();
    }
    public long Order{get{return Start>0?Start:Finish;}}
    public long Duration{get{return Start>0?(Finish>0?Finish-Start:State=="live"?Now-Start:0):0;}}
    public double? Speed{get{
      if(!Call)return Ordinary==null?(double?)null:Ordinary.Speed;
      return State=="done"&&EngineUs>0&&Output.HasValue&&!Conflict?(double?)Output.Value*1000000/EngineUs.Value:null;
    }}
    public string Time{get{return Local(Order).ToString("MM.dd HH:mm:ss")+(Start==0?" *":"");}}
    public string Topic{get{return Heading??Label;}}
    public string Source{get{return Compact?"압축":Phase=="final_answer"?"최종 답변":Phase=="tool"?"도구 호출":Phase=="commentary"?"진행 안내":App;}}
    public string Model{get{return Actual??(Requested!=null?Requested+" (요청)":Context!=null?Context+" (턴)":"—");}}
    public string Route{get{return Routed&&Mismatch?"변경·불일치":Routed?"변경 확인":Mismatch?"명칭 불일치":Conflict?"값 충돌":Actual==null||Requested==null?"미확인":"표기 일치";}}
    public string Status{get{
      switch(State){case "live":return "● 진행 중";case "done":return "완료";case "error":return "오류";case "stopped":return "중단";
        case "lost":return "종료 미확인";case "partial":return "부분 응답";default:return "기록";}}}
    public string InText{get{return Num(Input);}}
    public string OutText{get{return Num(Output);}}
    public string Elapsed{get{return Duration<=0?"—":Span(Duration);}}
    public string Tps{get{return Speed.HasValue?Speed.Value.ToString("0.0",C)+(Ordinary!=null&&Ordinary.Measured<Ordinary.Count?"*":""):"—";}}
    public string Cost{get{return PriceText(Money,Predicted,SomeMissing);}}
    public string DetailTitle{get{return Topic+"   ·   "+(Call?(Compact?"문맥 압축":"개별 호출"):"응답")+" "+Short(Id)+
      (Children==0?"":"   ·   일반 "+Ordinary.Count+"건   ·   압축 "+Compression.Count+"건");}}
    public string Timing{get{return "시작  "+At(Start)+"    "+(TtftMs.HasValue?"첫 토큰  "+Span(TtftMs):"첫 변경  "+At(First))+
      "    종료  "+At(Finish)+"    소요  "+(Duration>0?(Duration/1000.0).ToString("0.000",C)+"초":"—")+"    엔진  "+(EngineUs>0?(EngineUs.Value/1000000.0).ToString("0.000",C)+"초":"—")+
      (EngineCalls.HasValue?" ("+EngineCalls+"회)":Ordinary!=null&&Ordinary.Count>0?" ("+Ordinary.Measured+"/"+Ordinary.Count+"건)":"");}}
    public string Usage{get{return (Compact?"압축    ":!Call&&Children>0?"일반    ":"")+"입력  "+InText+"   캐시  "+Num(Cached)+"   출력  "+OutText+
      "   추론 토큰  "+Num(Reason)+"    TPS  "+Tps+"    환산  "+Cost+
      (Conflict?"  ·  값 충돌 제외":App=="ChatGPT"?"  ·  메시지 단위 관측":BaseRate?"  ·  Standard 단가 가정 포함":Predicted.HasValue?"  ·  요청·턴 설정 추정 포함":"");}}
    public string CompressionText{get{
      if(!Compact)return Compression!=null&&Compression.Count>0?Compression.Summary:"";
      if(!Before.HasValue&&!After.HasValue)return "문맥 압축  ·  압축 전후 문맥 크기 미확인";
      return "문맥 토큰  "+Num(Before)+"  →  "+Num(After)+(Before>0&&After.HasValue?"    변화  "+((double)After.Value/Before.Value-1).ToString("+0.0%;-0.0%;0%",C):"")+
        (Capacity.HasValue?"    한도  "+Num(Capacity):"")+(Window.HasValue?"    구간  "+Window:"");
    }}
    public string Basis{get{return MissingEnd?"종료 기록 없음 · 같은 대화에서 후속 턴 종료":Wire?(App=="ChatGPT"?"ChatGPT 스트림":Parent==null&&Call?"프록시 · 세션 미확인":"프록시 관측"):Children>0||Call?"로컬 사용량":"로컬 턴 기록";}}
  }
}
