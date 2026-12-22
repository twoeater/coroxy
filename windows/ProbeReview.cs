using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Coroxy {
  // Optional, read-only companion to a running Windows probe. It has no
  // listener, config writes or database file, and reads only projected events.
  sealed class ProbeReview {
    sealed class Journal {
      public long Offset;
      public string Salt;
      public DateTime Day;
      public readonly Dictionary<long,Row> Requests=new Dictionary<long,Row>();
    }
    readonly string folder;
    readonly Stats stats;
    readonly Collector sink;
    readonly History history;
    readonly Dictionary<string,Journal> files=new Dictionary<string,Journal>();
    readonly Dictionary<string,string> matches=new Dictionary<string,string>();
    readonly HashSet<string> unbound=new HashSet<string>();
    static readonly Regex FileName=new Regex(@"^events-wire-(\d{8})-\d{6}-\d{3,6}\.jsonl$");
    static readonly Regex Alias=new Regex(@"\A[a-f0-9]{24}\z");
    public ProbeReview(Stats s,string logs,string home){
      folder=logs;stats=s;sink=new Collector(s);history=new History(s,home){UsageObserved=Link};
    }
    // Recompute the probe's per-capture alias in memory. Never join on time,
    // usage or model. Re-key the live row when its local usage record arrives.
    void Link(string raw,string id,long at){
      var day=Entry.Local(at).Date;
      foreach(var salt in files.Values.Where(f=>f.Salt!=null&&Math.Abs((f.Day-day).Days)<=1).Select(f=>f.Salt).Distinct()){
        var key=new byte[16];
        for(int i=0;i<key.Length;i++)key[i]=Convert.ToByte(salt.Substring(2*i,2),16);
        string alias;
        using(var h=new HMACSHA256(key))alias=Stats.Hex(h.ComputeHash(Encoding.UTF8.GetBytes("response:"+raw))).Substring(0,24);
        string tag=salt+alias;
        if(!unbound.Remove(tag)){
          // A just-finished response can reach the rollout before the journal.
          if(at>=stats.Now()-120000)matches[tag]=id;
          continue;
        }
        matches[tag]=id;
        var temporary=stats.Id("probe",tag);var row=stats.Get(temporary);
        if(row.Count==0)continue;
        row["id"]=id;
        if(row.S("state")=="lost"||row.S("state")=="live"){row.Remove("state");row.Remove("finish");}
        stats.Put(row);
        stats.Db.Run("DELETE FROM events WHERE id=?",temporary);
        stats.Revision++;
      }
    }
    static long? Metric(Row r,string name,int factor,double limit){
      var v=r.Get(name);
      if(!(v is int||v is long||v is double||v is decimal))return null;
      double value=Convert.ToDouble(v);
      return value>=0&&value<=limit?(long?)Math.Round(value*factor):null;
    }
    void Event(Journal j,Row r){
      if(r.S("source")!="wire")return;
      string kind=r.S("event");
      if(kind=="capture.start"){
        if(j.Salt==null&&r.N("version")==1&&Stats.Valid(r.S("salt")))j.Salt=r.S("salt");
        return;
      }
      long at=r.N("at")??0;
      if(j.Salt==null||at<stats.Floor||at>stats.Now()+300000)return;
      long channel=r.N("channel")??-1;
      if(channel>=0&&(kind=="response.create"||kind=="request")){
        Row pending;
        if(j.Requests.TryGetValue(channel,out pending)){
          // Several sends before creation cannot be assigned by order.
          j.Requests[channel]=Row.Of("queued",pending.N("queued")+1);
        }else if(j.Requests.Count<256){
          j.Requests[channel]=Row.Of("queued",1,"requested",Stats.Name(r.S("model")),
            "effort_request",Stats.Pick(true,r.S("effort")),"tier_request",Stats.Pick(false,r.S("tier")),
            "compact",r.Yes("compaction_trigger")||r.S("route")=="compact");
        }
        return;
      }
      if(kind=="error"||kind=="exchange.end")j.Requests.Remove(channel);
      if(kind=="codex.rate_limits"){
        foreach(string k in new[]{"primary","secondary"})if(r.Get(k+"_pct")!=null)
          sink.Feed(Row.Of("type","quota","at",at,"bucket",k,"basis_points",Metric(r,k+"_pct",100,100),
            "minutes",r.N(k+"_window_minutes"),"reset",r.N(k+"_reset_at")??r.N(k+"_resets_at")));
        return;
      }
      if(!Alias.IsMatch(r.S("response")??""))return;
      string tag=j.Salt+r.S("response"),id;
      bool bound=matches.TryGetValue(tag,out id);
      if(!bound)id=stats.Id("probe",tag);
      var e=Row.Of("type","call","ref",id,"at",at);
      switch(kind){
        case "response.created":
          e["state"]="live";
          Row request;
          if(j.Requests.TryGetValue(channel,out request)){
            if(request.N("queued")==1){
              j.Requests.Remove(channel);
              foreach(var field in request)if(field.Key!="queued")e[field.Key]=field.Value;
            }else request["queued"]=request.N("queued")-1;
          }
          break;
        case "response.completed":
        case "response.result":
        case "compact.result":
          e["state"]="done";e["inp"]=r.N("input");e["out"]=r.N("output");e["cache"]=r.N("cached");
          e["writes"]=r.N("cache_write");e["reason"]=r.N("reasoning");break;
        case "response.failed":e["state"]="error";break;
        case "response.cancelled":e["state"]="stopped";break;
        case "response.incomplete":e["state"]="partial";break;
        case "stream.unfinished":e["state"]="lost";break;
        case "response.compaction.compacting":e["compact"]=1;break;
        case "response.output_item.added":
        case "response.output_item.done":
          var item=r.S("item_type");
          if(item=="compaction"||item=="context_compaction")e["compact"]=1;
          else if(item=="message")e["phase"]=r.S("phase");
          else if(item!=null&&item.EndsWith("_call",StringComparison.Ordinal))e["phase"]="tool";
          else return;
          break;
        case "response.output_text.delta":
        case "response.function_call_arguments.delta":
        case "response.custom_tool_call_input.delta":e["first"]=true;break;
        case "responsesapi.websocket_timing":
          if(r.S("critical_scope")!="response"||r.S("critical_coverage")!="complete")return;
          e["engine_us"]=Metric(r,"critical_engine_wall_ms",1000,9007199254740);
          if(!(e.N("engine_us")>0))return;
          e["engine_calls"]=r.N("critical_num_engine_calls");break;
        default:return;
      }
      if(r.S("route")=="compact"||r.N("output_compactions")>0)e["compact"]=1;
      e["actual"]=Stats.Name(r.S("model"));e["effort_report"]=r.S("effort");e["tier_report"]=r.S("tier");
      if(!bound)unbound.Add(tag);
      sink.Feed(e);
    }
    bool Read(string path,Journal j){
      if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return true;
      using(var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)){
        if(f.Length<=j.Offset)return true;
        f.Position=j.Offset;
        var bytes=new byte[(int)Math.Min(4194304,f.Length-f.Position)];
        int n=f.Read(bytes,0,bytes.Length),start=0;
        for(int i=0;i<n;i++)if(bytes[i]==10){
          if(i>start&&i-start<=8192){
            try{Event(j,Row.Parse(Encoding.UTF8.GetString(bytes,start,i-start)));}
            catch(ArgumentException){sink.Count("malformed");}
            catch(InvalidOperationException){sink.Count("malformed");}
          }
          start=i+1;
        }
        j.Offset+=start>0?start:n==4194304?n:0;
        return n<4194304;
      }
    }
    public void Tick(){
      stats.Prune();
      if((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0)throw new IOException("Unexpected journal link");
      bool caughtUp=true;
      stats.Db.Transaction(delegate{
        foreach(string path in Directory.EnumerateFiles(folder,"events-wire-*.jsonl").OrderBy(x=>x)){
          var m=FileName.Match(Path.GetFileName(path));DateTime day;
          if(!m.Success||!DateTime.TryParseExact(m.Groups[1].Value,"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out day)
             ||day<Entry.Local(stats.Floor).Date)continue;
          Journal j;
          if(!files.TryGetValue(path,out j))files[path]=j=new Journal{Day=day};
          try{caughtUp&=Read(path,j);}catch(IOException){sink.Count("gap");}catch(UnauthorizedAccessException){sink.Count("gap");}
        }
      });
      if(caughtUp)history.Tick();
      stats.Health("beat",stats.Now());stats.Health("revision",stats.Revision);stats.Health("journals",files.Count);
    }
  }

  sealed class ProbeWindow:IDisposable {
    readonly ManualResetEvent stop=new ManualResetEvent(false);
    readonly Thread worker;
    sealed class Snapshot {
      public List<Entry> Rows;
      public Dictionary<string,string> Health;
    }
    volatile Snapshot current;
    public ProbeWindow(string folder){
      worker=new Thread(new ThreadStart(delegate{
        var key=new byte[32];using(var random=RandomNumberGenerator.Create())random.GetBytes(key);
        try{
          using(var s=new Stats(":memory:",key))
          using(var view=new Store(s.Db.Handle)){
            var reader=new ProbeReview(s,folder,Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex"));
            long previous=-1;List<Entry> rows=null;
            do{
              reader.Tick();
              if(previous!=s.Revision){rows=view.All();previous=s.Revision;}
              current=new Snapshot{Rows=rows,Health=view.Health()};
            }while(!stop.WaitOne(900));
          }
        }catch{current=null;}
      })){IsBackground=true};
      worker.Start();
    }
    public bool Read(out List<Entry> rows,out Dictionary<string,string> health){
      var snapshot=current;
      rows=snapshot==null?new List<Entry>():snapshot.Rows;
      health=snapshot==null?new Dictionary<string,string>():snapshot.Health;
      return snapshot!=null;
    }
    public void Dispose(){stop.Set();if(worker.Join(3000))stop.Dispose();}
  }
}
