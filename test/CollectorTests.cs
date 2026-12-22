using System;
using System.Linq;
using System.IO;
using System.Collections.Generic;
namespace Coroxy {
  static class CollectorTests {
    static void Check(bool ok,string name){if(!ok)throw new Exception(name);}
    static void Metrics(){
      long now=Stats.Time();
      using(var s=new Stats(":memory:",new byte[32],()=>now))
      using(var db=new Store(s.Db.Handle)){
        var c=new Collector(s);
        var chat=s.Id("chat","fixture");var turn=s.Id("turn","fixture");
        s.Chat(chat,"Codex","fixture",chat,"fixture");
        s.Put(Row.Of("id",turn,"kind","turn","state","done","chat",chat,"start",now-90000,"finish",now,"ttft_ms",425));
        for(int k=0;k<4;k++){
          string id=s.Id("response","fixture"+k);
          var timing=Row.Of("type","call","ref",id,"at",now-40,"engine_us",k==0?2000000:k==1?500000:0,"engine_calls",1);
          if(k==0)c.Feed(timing);
          c.Feed(Row.Of("type","call","ref",id,"at",now-10000,"state","live","requested","gpt-6.3-astra"));
          if(k==3){
            for(int n=0;n<3;n++)c.Feed(Row.Of("type","call","ref",id,"at",now-60,"compact",true));
            Check(s.Get(id).Yes("compact")&&s.Get(id).S("state")=="live","live compaction");
          }
          c.Feed(Row.Of("type","call","ref",id,"at",now-10,"state","done","actual","gpt-6.3-astra",
            "inp",2000,"cache",400,"writes",0,"out",k==0?70:k==1?30:k==2?150:400,"reason",10,"tier_report","default","phase","DO_NOT_STORE"));
          if(k>0)c.Feed(timing);
          s.Put(Row.Of("id",id,"chat",chat,"parent",turn,"compact",0));
        }
        var all=db.All();var parent=all.Single(x=>!x.Call);var compact=all.Single(x=>x.Compact);
        Check(all.Count==5&&parent.Children==4&&parent.Ordinary.Count==3&&parent.Compression.Count==1,"classified once");
        Check(parent.Input==6000&&parent.Output==250&&parent.Compression.Input==2000&&parent.Compression.Output==400,"split usage");
        Check(parent.Ordinary.Measured==2&&parent.Speed==40&&parent.Tps=="40.0*"&&parent.TtftMs==425,"weighted engine TPS, coverage");
        Check(all.Single(x=>x.Call&&x.Output==70).Speed==35&&all.Single(x=>x.Output==150).Speed==null,"timing source");
        Check(compact.Duration==9990&&compact.Speed==null&&compact.Tps=="—"&&compact.Phase==null,"no elapsed fallback");
        Check(Math.Abs(parent.Money.Value-.04888)<1e-9&&compact.Money==.02896,"split cost");
        var label=Overview.Show(all,"",delegate(int i,string text,string legend){if(i==3)Check(text=="40.0","aggregate speed");});
        Check(label.Contains("$0.07784")&&label.Contains("$0.02896"),"overall price only once");
        var cards=new string[5];
        Overview.Show(all,turn,(i,value,detail)=>cards[i]=value);
        for(int i=0;i<cards.Length;i++){
          var query=new TrendQuery(i,"fixture",chat,"Codex","fix",turn,0,null,null,items=>items);
          var series=query.Read(all,0,now+1);
          Check(series.Total.Text==cards[i],"chart matches card "+i);
          var point=series.Points.Single(v=>v!=null);
          Check(point.Text==cards[i],"bin matches card "+i);
          if(i==3)Check(point.Legend=="측정 2 / 3건","chart engine coverage");
        }
        Console.WriteLine("PASS all five charts: selected turn, compaction exclusion, engine TPS and estimated costs");
        var subset=parent.Subset(new List<Entry>{compact});
        Check(subset.Ordinary.Count==0&&subset.Output==null&&subset.Speed==null&&subset.Money==null&&subset.Compression.Money==compact.Money,"compact-only subset");
        c.Feed(Row.Of("type","quota","at",now,"bucket","primary","basis_points",1250,"minutes",10080));
        Check(Entry.Quota(db.Health()).Contains("7일 12.5%"),"rate limit");
      }
      Console.WriteLine("PASS engine TPS, direction-independent linkage, separated costs, coverage and quota");
    }
    static void Rollouts(){
      string home=Path.GetFullPath(Path.Combine(".probe-tmp","fixture-"+Guid.NewGuid().ToString("N")));
      string day=Path.Combine(home,"sessions",DateTime.Today.ToString("yyyy/MM/dd",System.Globalization.CultureInfo.InvariantCulture));
      Directory.CreateDirectory(day);
      string thread=Guid.NewGuid().ToString(),root=Path.Combine(day,"rollout-2026-12-22T01-02-03-"+thread);
      string old=root+".jsonl",current=root+"_"+Guid.NewGuid()+".jsonl";
      long now=Stats.Time();var json=Row.Json();json.MaxJsonLength=2000000;
      Func<string,Row,string> line=(type,p)=>json.Serialize(Row.Of("timestamp",DateTimeOffset.FromUnixTimeMilliseconds(now-55).ToString("o"),"type",type,"payload",p))+"\n";
      var record=Row.Of("thread_id",thread,"turn_id","T","response_id","R","model","gpt-6.3-astra",
        "usage",Row.Of("input_tokens",2000,"output_tokens",70,"cached_input_tokens",400,"cache_write_input_tokens",0));
      Func<int,int,string> gauge=(input,total)=>line("event_msg",Row.Of("type","token_count","info",
        Row.Of("last_token_usage",Row.Of("input_tokens",input,"output_tokens",0,"total_tokens",total),"model_context_window",258400)));
      File.WriteAllText(old,gauge(990,2050)+line("token_usage_record",record)+line("compacted",
        Row.Of("message","DO_NOT_STORE","replacement_history",new[]{new string('a',600000)},"compaction_response_id","R",
          "window_number",3,"latest_token_usage_record",record))+gauge(0,296)+line("event_msg",
        Row.Of("type","item_completed","turn_id","T","thread_id",thread,"item",Row.Of("type","ContextCompaction"),
          "started_at_ms",now-99055,"completed_at_ms",now-5)));
      File.WriteAllText(current,line("token_usage_record",record)+line("event_msg",Row.Of("type","task_complete","turn_id","T",
        "started_at",now-150000,"completed_at",now-1,"time_to_first_token_ms",825)));
      using(var state=new Sql(Path.Combine(home,"state_5.sqlite"))){
        state.Run("CREATE TABLE threads(id,cwd,project_id,rollout_path,name,first_user_message,updated_at)");
        state.Run("INSERT INTO threads VALUES(?,?,?,?,?,?,?)",thread,home,null,current,"demo","DO_NOT_STORE",now/1000);
      }
      using(var s=new Stats(":memory:",new byte[32],()=>now))
      using(var db=new Store(s.Db.Handle)){
        var h=new History(s,home);h.Catalog();h.Tick();h.Tick();
        var entries=db.All();var call=entries.Single(x=>x.Call);
        Check(call.Compact&&call.Duration==99050&&call.Window==3&&call.Before==2050&&call.After==296&&call.Capacity==258400,"compaction timing and context reset");
        Check(call.Input==2000&&call.Output==70&&call.Money==.01576&&entries.Single(x=>!x.Call).TtftMs==825,"no rebilling");
        Check(!json.Serialize(s.Db.Query("SELECT * FROM presentation")).Contains("DO_NOT_STORE"),"rollout redaction");
      }
      var log=Path.Combine(home,"events-wire-"+DateTime.Today.ToString("yyyyMMdd")+"-010203-456789.jsonl");
      using(var s=new Stats(":memory:",new byte[32],()=>now))
      using(var db=new Store(s.Db.Handle)){
        var alias=s.Id("response","R").Substring(0,24);
        Func<string,long,Row,string> packet=(name,at,p)=>{
          p["event"]=name;p["at"]=at;p["source"]="wire";p["channel"]=1;
          if(name.StartsWith("response.")&&name!="response.create")p["response"]=alias;
          return json.Serialize(p)+"\n";
        };
        var start=packet("capture.start",now-200000,Row.Of("version",1,"salt",new string('0',32)))+
          packet("response.create",now-101000,Row.Of("compaction_trigger",true,"effort","high","tier","default"))+
          packet("response.created",now-99000,Row.Of("model","gpt-6.3-astra"));
        string timing=packet("responsesapi.websocket_timing",now-80,Row.Of("response",alias,"critical_scope","response",
          "critical_coverage","complete","critical_engine_wall_ms",2000.25,"num_sampled_tokens_total",5000));
        File.WriteAllText(log,start+timing.Substring(0,10));
        var review=new ProbeReview(s,home,home);review.Tick();
        Check(db.All().Single(x=>x.Call).Speed==null,"partial journal");
        File.AppendAllText(log,timing.Substring(10)+packet("response.completed",now-20,Row.Of("input",2000,"output",70,"tier","default")));
        review.Tick();review.Tick();
        var call=db.All().Single(x=>x.Call);
        Check(call.Parent!=null&&call.Compact&&call.EngineUs==2000250&&call.Duration==99050&&call.Effort.Request=="high","journal correlation");
        Check(call.Tps=="35.0"&&call.Money==.01576&&call.Predicted==null,"journal cost and speed");
      }
      foreach(string file in new[]{old,current,log,Path.Combine(home,"state_5.sqlite")})File.Delete(file);
      for(string dir=day;dir.StartsWith(home,StringComparison.Ordinal);dir=Path.GetDirectoryName(dir))Directory.Delete(dir);
      Console.WriteLine("PASS split rollouts, oversized compaction, duration, context gauges, TTFT and deduplication");
    }
    static void MissingEnds(){
      string home=Path.GetFullPath(Path.Combine(".probe-tmp","turns-"+Guid.NewGuid().ToString("N")));
      Directory.CreateDirectory(home);
      var catalog=Path.Combine(home,"state_5.sqlite");var history=Path.Combine(home,"thread_history_1.sqlite");
      string thread=Guid.NewGuid().ToString(),part=Guid.NewGuid().ToString(),other=Guid.NewGuid().ToString();
      long now=Stats.Time()/1000;
      try{
        using(var state=new Sql(catalog))
        using(var source=new Sql(history))
        using(var s=new Stats(":memory:",new byte[32]))
        using(var view=new Store(s.Db.Handle)){
          state.Run("CREATE TABLE threads(id,cwd,project_id,rollout_path,name,first_user_message,updated_at)");
          state.Run("INSERT INTO threads VALUES(?,?,?,?,?,?,?)",thread,home,null,Path.Combine(home,"rollout-"+thread+"_"+part+".jsonl"),"sample",null,now);
          state.Run("INSERT INTO threads VALUES(?,?,?,?,?,?,?)",other,home,null,Path.Combine(home,"rollout-"+other+".jsonl"),"sample",null,now);
          source.Run("CREATE TABLE thread_turns(thread_id,turn_id,status,started_at,completed_at,rollout_ordinal,root_turn_id)");
          source.Run("CREATE TABLE thread_items(thread_id,turn_id,item_type)");
          var h=new History(s,home);
          Func<string,string> id=t=>s.Id("turn",thread+"/"+t);
          Func<string,Entry> get=t=>view.All().Single(e=>e.Id==id(t));
          int seq=0;
          foreach(var t in new[]{"a","b","hasItem","hasCall","nested","noUser","later"}){
            source.Run("INSERT INTO thread_turns VALUES(?,?,?,?,?,?,?)",part,t,"inProgress",now-20000+seq,null,seq++,t=="nested"?"a":t);
            if(t!="noUser")source.Run("INSERT INTO thread_items VALUES(?,?,'userMessage')",part,t);
          }
          source.Run("INSERT INTO thread_items VALUES(?,'hasItem','agentMessage')",part);
          source.Run("INSERT INTO thread_turns VALUES(?,'parallel','completed',?,?,9,'parallel')",other,now-15,now-10);
          source.Run("INSERT INTO thread_turns VALUES(?,'child','completed',?,?,10,'a')",part,now-14,now-9);
          h.Catalog();
          Check(get("a").State=="live"&&get("later").State=="live","no age, child, parallel or in-progress timeout");
          s.Put(Row.Of("id",s.Id("response","call"),"kind","call","state","live","parent",id("hasCall"),
            "chat",s.Id("codex",thread),"start",(now-80)*1000));
          source.Run("UPDATE thread_turns SET status='failed',completed_at=? WHERE turn_id='later'",now-1);
          h.Catalog();
          var a=get("a");
          Check(view.All().Count(e=>e.MissingEnd)==2&&a.MissingEnd&&get("b").State=="lost","only empty superseded roots");
          Check(a.Status=="종료 미확인"&&a.Elapsed=="—"&&a.Finish==0&&a.Cost=="—"&&a.Tps=="—","no fabricated metrics");
          Check(s.Get(id("a")).S("state")=="live"&&get("later").State=="error","original and explicit states preserved");
          foreach(var t in new[]{"hasItem","hasCall","nested","noUser"})Check(get(t).State=="live","protected "+t);
          long revision=s.Revision;h.Catalog();Check(s.Revision==revision,"stable repeated catalog");
          source.Run("UPDATE thread_turns SET status='completed',completed_at=? WHERE turn_id='a'",now-2);
          source.Run("INSERT INTO thread_items VALUES(?,'b','agentMessage')",part);
          h.Catalog();
          Check(get("a").State=="done"&&get("a").Finish==(now-2)*1000&&get("b").State=="live","late evidence wins");
          source.Run("DROP TABLE thread_items");h.Catalog();
          Check(get("hasItem").State=="live"&&get("later").State=="error","old catalog fallback");
        }
      }finally{File.Delete(catalog);File.Delete(history);Directory.Delete(home);}
      Console.WriteLine("PASS missing Codex ends, late recovery, parallel sessions, children, no fabricated metrics");
    }
    static void Standard(){
      long now=Stats.Time();
      var prices=Row.Of("requested","gpt-6.3-astra","inp",2000,"out",70,"cache",400,"writes",0);
      Check(Stats.Price(prices)==.01576,"standard");
      prices["tier_request"]="priority";Check(Stats.Price(prices)==.03152,"fast");
      prices["tier_report"]="default";Check(Stats.Price(prices)==.01576,"reported override");
      prices["writes"]=1;Check(Stats.Price(prices)==null,"cache write");
      long boundary=new DateTimeOffset(new DateTime(2027,2,3)).ToUnixTimeMilliseconds();
      Check(Stats.Cutoff(boundary)==new DateTimeOffset(new DateTime(2026,11,1)).ToUnixTimeMilliseconds(),"calendar");
      foreach(bool first in new[]{true,false}){
        using(var s=new Stats(":memory:",new byte[32],()=>now)){
          var c=new Collector(s);var h=new History(s,"");
          string chat=s.Id("codex","thread"),turn=s.Id("turn","thread/turn"),id=s.Id("response","call1");
          s.Chat(chat,"Codex","workspace",chat,"sample");
          Action<string,Row> eventRow=(t,p)=>{
            p["turn_id"]="turn";
            h.Observe("thread",chat,Row.Of("type",t,"timestamp",DateTimeOffset.FromUnixTimeMilliseconds(now-900).ToString("o"),"payload",p));
          };
          Action log=delegate{
            eventRow("event_msg",Row.Of("type","task_started","started_at",now-8000));
            eventRow("turn_context",Row.Of("model","gpt-6.3-astra","effort","max"));
            eventRow("token_usage_record",Row.Of("model","gpt-6.3-astra","response_id","call1","thread_id","thread","usage",
              Row.Of("input_tokens",2000,"cached_input_tokens",400,"output_tokens",70,"cache_write_input_tokens",0)));
          };
          if(first)log();
          c.Feed(Row.Of("type","call","ref",id,"at",now-4200,"state","live","effort_request","high","tier_request","priority","tier_report","auto"));
          if(!first)Check(s.Get(id).S("state")=="live","live");
          c.Feed(Row.Of("type","call","ref",id,"at",now-1000,"state","done","actual","gpt-6.3-astra","inp",2000,"out",70,"cache",400,"writes",0,
            "tier_report","default","effort_report","high","text","DO_NOT_STORE"));
          if(!first)log();
          log();
          var row=s.Get(id);
          Check(row.S("parent")==turn&&row.S("chat")==chat&&row.N("finish")-row.N("start")==3200,"linked timing");
          Check(row.S("effort_turn")=="max"&&row.S("tier_request")=="priority"&&row.S("tier_report")=="default"&&row.S("effort_report")=="high","mode");
          Check((double)row["cost"]==.01576&&s.Db.One("SELECT count(*) n FROM presentation WHERE kind='call'").N("n")==1,"cost and dedupe");
          c.Feed(Row.Of("type","call","ref",id,"at",now-5,"state","done","out",55));
          Check(s.Get(id).Yes("conflict")&&s.Get(id).Get("cost")==null,"conflict");
          string other=s.Id("chat","another");
          c.Feed(Row.Of("type","chat","ref",other,"at",now-600,"state","live","tier_request","fast","text","DO_NOT_STORE"));
          c.Feed(Row.Of("type","chat","ref",other,"at",now-100,"state","lost","effort_report","DO_NOT_STORE"));
          Check(s.Get(other).S("state")=="lost"&&s.Get(other).N("out")==null,"chat status");
          Check(!Row.Json().Serialize(s.Db.Query("SELECT * FROM presentation")).Contains("DO_NOT_STORE"),"redaction");
          long save=now;now=new DateTimeOffset(DateTime.Today.AddMonths(5)).ToUnixTimeMilliseconds();s.Prune();
          Check(s.Db.One("SELECT count(*) n FROM events").N("n")==0,"prune");now=save;
        }
      }
      Console.WriteLine("PASS C# pricing, identity, linkage, mode sources, retention, redaction and conflicts");
    }
    static void Replay(){
      string thread=Environment.GetEnvironmentVariable("CODEX_THREAD_ID");
      Check(!String.IsNullOrEmpty(thread),"current thread");
      using(var s=new Stats(":memory:",new byte[32])){
        var h=new ProbeReview(s,Path.GetFullPath(@"release\Coroxy-ProxyProbe\logs"),Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex"));
        for(int i=0;i<16;i++)h.Tick();
        var chat=s.Id("codex",thread);
        var r=s.Db.One("SELECT count(*) calls,sum(compact) compacts,count(item_start) timed,sum(item_finish-item_start) duration,"+
          "sum(compact*inp) input,sum(compact*out) output,sum(compact*cost) usd,count(ctx_after) resets,sum(conflict) conflicts,"+
          "sum(wire) proxy,count(engine_us) engines FROM events WHERE chat=? AND kind='call'",chat);
        Console.WriteLine(Row.Json().Serialize(r));
        using(var db=new Store(s.Db.Handle)){
          var calls=db.All().Where(x=>x.Call&&x.Chat==chat).ToList();
          var c=new CallTotals(calls.Where(x=>x.Compact));var a=new CallTotals(calls.Where(x=>!x.Compact));
          Console.WriteLine("normal={0} measured={1} tps={2} compact={3} measured={4} tps={5}",a.Count,a.Measured,a.Tps,c.Count,c.Measured,c.Tps);
        }
        Check(r.N("calls")>0&&s.Db.One("select v from health where k='fileErrors'").S("v")=="0","replay");
      }
    }
    static void Listeners(){
      string root=Path.GetFullPath(@"release\Coroxy");
      var cfg=Launch.Verify(root);
      using(var s=new Stats(":memory:",new byte[32])){
        var sink=new Collector(s);
        using(var relay=new Relay(root,s,sink)){
          for(int i=0;i<140&&!relay.Ready;i++){
            relay.Tick(cfg);System.Threading.Thread.Sleep(70);
          }
          Check(relay.Ready&&relay.Pid>0,"bundled forward proxy");
          Console.WriteLine("PASS C# bundled forward proxy and Windows certificate check");
        }
      }
    }
    static void Compare(){
      string folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Coroxy","Data");
      using(var original=new Sql(Path.Combine(folder,"coroxy.sqlite"),true))
      using(var s=new Stats(":memory:",File.ReadAllBytes(Path.Combine(folder,"identity.bin")))){
        var old=original.Query("select id,kind,wire,inp,out,cost,effort_turn from events where coalesce(start,finish)>=?",s.Floor);
        var history=new History(s,Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex"));
        for(int n=0;n<80;n++)history.Tick();
        var curr=s.Db.Query("select id,kind,wire,inp,out,cost,effort_turn from events").ToDictionary(r=>r.S("id"));
        int missing=0,unmatched=0,usage=0,effort=0,price=0,compared=0;
        foreach(var o in old){
          Row r;
          if(!curr.TryGetValue(o.S("id"),out r)){if(o.Yes("wire"))unmatched++;else missing++;continue;}
          compared++;
          if(o.S("effort_turn")!=r.S("effort_turn"))effort++;
          if(o.S("kind")!="call"||o.Yes("wire"))continue;
          if(o.N("inp")!=r.N("inp")||o.N("out")!=r.N("out"))usage++;
          if(Math.Abs(Convert.ToDouble(o.Get("cost"))-Convert.ToDouble(r.Get("cost")))>1e-9)price++;
        }
        Console.WriteLine("previous={0} replayed={1} matched={2} wireOnly={3} missing={4} usageDiff={5} effortDiff={6} priceDiff={7} files={8} fileErrors={9}",
          old.Count,curr.Count,compared,unmatched,missing,usage,effort,price,s.Db.One("select v from health where k='files'").S("v"),s.Db.One("select v from health where k='fileErrors'").S("v"));
        Check(missing+usage+effort+price==0&&compared>0,"parity");
      }
    }
    public static int Main(string[] args){
      try{
        Standard();Metrics();Rollouts();MissingEnds();
        if(args.Contains("--replay"))Replay();
        if(args.Contains("--listeners"))Listeners();
        if(args.Contains("--compare"))Compare();
        return 0;
      }catch(Exception e){Console.WriteLine(e.GetType().Name+" "+e.Message+" "+e.StackTrace);return 1;}
    }
  }
}
