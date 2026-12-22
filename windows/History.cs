using System;
using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace Coroxy {
  // The catalog supplies titles and turn boundaries. Only selected metadata records
  // from local rollouts contribute usage. Never infer a session from timestamps.
  sealed class History {
    readonly Stats s;
    readonly string home;
    public Action<string,string,long> UsageObserved {get;set;}
    long catalogTime;
    int errors;
    readonly Dictionary<string,Tail> files=new Dictionary<string,Tail>();
    readonly Dictionary<string,Cursor> streams=new Dictionary<string,Cursor>();
    readonly Dictionary<string,Row> contexts=new Dictionary<string,Row>();
    static readonly Regex Uuid=new Regex(@"^[a-fA-F0-9-]{36}$");
    static readonly Regex Short=new Regex(@"^[a-zA-Z0-9_-]{1,180}$");
    static readonly Regex Header=new Regex(@"^\s*\{\s*""timestamp""\s*:\s*""[^""]+""\s*,\s*(?:""ordinal""\s*:\s*\d+\s*,\s*)?""type""\s*:\s*""(token_usage_record|event_msg|turn_context|compacted)""");
    static readonly Regex Event=new Regex(@"""type""\s*:\s*""(task_started|task_complete|turn_aborted|model_rerouted|token_count|ContextCompaction)""");
    static readonly Regex Part=new Regex(@"^rollout-\d{4}-\d\d-\d\dT\d\d-\d\d-\d\d-([a-fA-F0-9-]{36})(?:_([a-fA-F0-9-]{36}))?\.jsonl$");
    sealed class Cursor {
      public long? Size,Limit;
      public string Pending,Parent;
      public long At;
    }
    sealed class Tail {
      public string Chat,FileName,Thread;
      public Cursor State=new Cursor();
      public long Offset;
      public bool Skip,Idle;
      public MemoryStream Carry=new MemoryStream();
    }
    public History(Stats stats,string codexHome){s=stats;home=codexHome;}
    static string Clean(string path){
      if(String.IsNullOrWhiteSpace(path))return "";
      return path.StartsWith(@"\\?\",StringComparison.Ordinal)?path.Substring(4):path;
    }
    static long? Ms(long? n){return n<100000000000L?n*1000:n;}
    static string Status(string st){
      switch(st){case "completed":return "done";case "failed":return "error";case "interrupted":case "cancelled":return "stopped";case "inProgress":return "live";default:return "unknown";}
    }
    // A failed send can leave an inProgress turn with only the user's message.
    // Require a later, finished root turn in the same physical rollout. A long
    // wait, a different session, or an overlapping child task is not evidence.
    static List<Row> Turns(Sql db,long floor){
      const string cols="SELECT t.thread_id,t.turn_id,t.status,t.started_at,t.completed_at";
      const string from=" FROM thread_turns t WHERE t.started_at>=? ORDER BY t.started_at";
      const string check=@", CASE WHEN t.status='inProgress' AND t.completed_at IS NULL
        AND t.root_turn_id=t.turn_id AND EXISTS (
          SELECT 1 FROM thread_turns n WHERE n.thread_id=t.thread_id
          AND n.rollout_ordinal>t.rollout_ordinal AND n.started_at>t.started_at
          AND n.root_turn_id=n.turn_id AND n.completed_at>=n.started_at
          AND n.status IN ('completed','failed','interrupted','cancelled'))
        AND EXISTS (SELECT 1 FROM thread_items i WHERE i.thread_id=t.thread_id AND i.turn_id=t.turn_id
          AND i.item_type='userMessage')
        AND NOT EXISTS (SELECT 1 FROM thread_items i WHERE i.thread_id=t.thread_id AND i.turn_id=t.turn_id
          AND i.item_type IS NOT 'userMessage')
        THEN 1 ELSE 0 END AS missing_end";
      try{return db.Query(cols+check+from,floor);}
      catch(IOException){return db.Query(cols+from,floor);} // Older catalogs lack item or root metadata.
    }
    bool IsLocal(string path){
      var comparison=Path.DirectorySeparatorChar=='\\'?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
      if(!new[]{"sessions","archived_sessions"}.Any(p=>path.StartsWith(Path.Combine(home,p)+Path.DirectorySeparatorChar,comparison)))return false;
      for(string p=path;!String.Equals(p,home,StringComparison.OrdinalIgnoreCase);p=Path.GetDirectoryName(p)){
        if(String.IsNullOrEmpty(p)||(File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)return false;
      }
      return true;
    }
    // state_5 points at the newest part only. Index dated folders once per
    // catalog pass and bind earlier parts solely by their exact thread UUID.
    void Parts(string folder,int depth,Dictionary<string,Row> people,Dictionary<string,string> aliases){
      try{
        if(!Directory.Exists(folder)||(File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0)return;
        if(depth>0){
          foreach(var dir in Directory.EnumerateDirectories(folder))
            if(Regex.IsMatch(Path.GetFileName(dir),depth==3?@"^\d{4}$":@"^\d{2}$"))Parts(dir,depth-1,people,aliases);
          return;
        }
        foreach(var path in Directory.EnumerateFiles(folder,"rollout-*.jsonl")){
          var m=Part.Match(Path.GetFileName(path));Row person;
          if(!m.Success||!people.TryGetValue(m.Groups[1].Value,out person))continue;
          string tid=m.Groups[1].Value;
          if(m.Groups[2].Success)aliases[m.Groups[2].Value]=tid;
          if(!files.ContainsKey(path)&&File.GetLastWriteTimeUtc(path)>=DateTimeOffset.FromUnixTimeMilliseconds(s.Floor).UtcDateTime&&IsLocal(path))
            files[path]=new Tail{Chat=person.S("id"),Thread=tid,FileName=path};
        }
      }catch(IOException){}catch(UnauthorizedAccessException){}
    }
    public void Catalog(){
      var people=new Dictionary<string,Row>();var aliases=new Dictionary<string,string>();
      using(var state=new Sql(Path.Combine(home,"state_5.sqlite"),true)){
        foreach(var c in state.Query("SELECT id,cwd,project_id,rollout_path,CASE WHEN name IS NOT NULL AND name IS NOT first_user_message THEN name END label FROM threads WHERE updated_at>=? ORDER BY updated_at DESC",s.Floor/1000)){
          var tid=c.S("id");if(!Uuid.IsMatch(tid??""))continue;
          var folder=Clean(c.S("cwd")).TrimEnd('\\','/');
          var project=c.S("project_id");
          var group=s.Id("workspace",String.IsNullOrEmpty(project)?folder.ToLowerInvariant():project);
          var name=String.IsNullOrEmpty(project)?Stats.Title(folder.Split('\\','/').Last())??"작업 폴더 미상":"프로젝트 "+group.Substring(0,6);
          var chat=s.Id("codex",tid);
          people[tid]=Row.Of("id",chat,"project",name,"group",group,"label",Stats.Title(c.S("label")));
          try{
            string path=Path.GetFullPath(Clean(c.S("rollout_path")));
            var suffix=Regex.Match(Path.GetFileName(path),@"-([a-fA-F0-9-]{36})_([a-fA-F0-9-]{36})\.jsonl$");
            bool paired=suffix.Success&&suffix.Groups[1].Value==tid;
            if(paired)aliases[suffix.Groups[2].Value]=tid;
            if(!paired&&!path.EndsWith("-"+tid+".jsonl",StringComparison.Ordinal))continue;
            if(!files.ContainsKey(path)&&IsLocal(path))files[path]=new Tail{Chat=chat,Thread=tid,FileName=path};
          }catch(IOException){}catch(UnauthorizedAccessException){}catch(ArgumentException){}
        }
      }
      Parts(Path.Combine(home,"sessions"),3,people,aliases);
      Parts(Path.Combine(home,"archived_sessions"),0,people,aliases);
      foreach(var file in files.Values.ToList()){
        if(!people.ContainsKey(file.Thread))files.Remove(file.FileName);
        else file.Idle=false;
      }
      var turns=new List<Row>();
      try{
        using(var db=new Sql(Path.Combine(home,"thread_history_1.sqlite"),true))
          turns=Turns(db,s.Floor/1000);
        s.Health("turns","ok");
      }catch(IOException){s.Health("turns","unknown");}
      s.Db.Transaction(delegate{
        var added=new HashSet<string>();
        var missingEnds=new HashSet<string>();
        foreach(var t in turns){
          string k=t.S("thread_id")??"",turn=t.S("turn_id");
          if(!people.ContainsKey(k)&&!aliases.TryGetValue(k,out k))continue;
          if(!Short.IsMatch(turn??""))continue;
          var person=people[k];var chat=person.S("id");
          if(added.Add(k))Add(person);
          var id=s.Id("turn",k+"/"+turn);var old=s.Get(id);var state=Status(t.S("status"));
          if(t.Yes("missing_end"))missingEnds.Add(id);
          if(old.S("state")==state||(state=="live"&&old.N("finish")!=null))continue;
          s.Put(Row.Of("id",id,"chat",chat,"kind","turn","state",state,
            "start",old.N("start")??Ms(t.N("started_at")),"finish",old.N("finish")??Ms(t.N("completed_at"))));
        }
        if(turns.Count>0&&Stats.SyncMissingEnds(s.Db,missingEnds))s.Revision++;
        foreach(var f in files.Values)if(added.Add(f.Thread))Add(people[f.Thread]);
      });
      s.Health("history","ok");catalogTime=s.Now();
    }
    void Add(Row p){s.Chat(p.S("id"),"Codex",p.S("project"),p.S("group"),p.S("label"));}
    public void Tick(){
      if(catalogTime==0||s.Now()-catalogTime>=12000){
        try{Catalog();}catch{catalogTime=s.Now();s.Health("history","unknown");}
      }
      foreach(var entry in files.ToList()){
        try{if(!entry.Value.Idle)Read(entry.Value.Thread,entry.Value);}catch{errors++;files.Remove(entry.Key);}
      }
      s.Health("files",files.Count);s.Health("fileErrors",errors);
    }
    void Read(string thread,Tail tail){
      if(!IsLocal(tail.FileName))throw new IOException("Unexpected rollout link");
      using(var f=new FileStream(tail.FileName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)){
        long size=f.Length;
        if(size<tail.Offset){tail.Offset=0;tail.Carry.SetLength(0);tail.Skip=false;tail.State=new Cursor();}
        if(size==tail.Offset){
          tail.Idle=File.GetLastWriteTimeUtc(tail.FileName)<DateTime.UtcNow.AddMinutes(-5);
          return;
        }
        long end=Math.Min(size,tail.Offset+4194304);
        var batch=new List<Row>();var buf=new byte[131072];
        f.Position=tail.Offset;
        while(f.Position<end){
          int n=f.Read(buf,0,(int)Math.Min(buf.Length,end-f.Position));if(n==0)break;
          for(int from=0;from<n;){
            int lf=Array.IndexOf(buf,(byte)10,from,n-from);
            int len=(lf<0?n:lf)-from;
            if(!tail.Skip&&tail.Carry.Length+len>524288){
              var prefix=Encoding.UTF8.GetString(tail.Carry.GetBuffer(),0,220);
              tail.Skip=tail.Carry.Length+len>8388608||Header.Match(prefix).Groups[1].Value!="compacted";
            }
            if(!tail.Skip)tail.Carry.Write(buf,from,len);
            if(lf<0)break;
            if(!tail.Skip){
              var a=tail.Carry.GetBuffer();int length=(int)tail.Carry.Length;
              var head=Encoding.UTF8.GetString(a,0,Math.Min(360,length));
              var m=Header.Match(head);
              if(m.Success&&(m.Groups[1].Value!="event_msg"||Event.IsMatch(head))){
                try{
                  var text=Encoding.UTF8.GetString(a,0,length);
                  batch.Add(m.Groups[1].Value=="compacted"?Row.Compaction(text):Row.Parse(text));
                }catch{errors++;}
              }
            }
            if(tail.Carry.Capacity>524288)tail.Carry=new MemoryStream();
            else tail.Carry.SetLength(0);
            tail.Skip=false;from=lf+1;
          }
        }
        if(batch.Count>0)s.Db.Transaction(delegate{foreach(var item in batch)Observe(thread,tail.Chat,item,tail.State);});
        tail.Offset=f.Position;
      }
    }
    public void Observe(string thread,string chat,Row item){
      Cursor stream;
      if(!streams.TryGetValue(thread,out stream))streams[thread]=stream=new Cursor();
      Observe(thread,chat,item,stream);
    }
    void Observe(string thread,string chat,Row item,Cursor cursor){
      Row p=item.Sub("payload");DateTimeOffset stamp;
      if((p.S("thread_id")!=null&&p.S("thread_id")!=thread)||!DateTimeOffset.TryParse(item.S("timestamp"),CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out stamp))return;
      long at=stamp.ToUnixTimeMilliseconds();if(at<s.Floor||at>s.Now()+300000)return;
      if(item.S("type")=="compacted"){
        string rid=p.S("compaction_response_id");var last=p.Sub("latest_token_usage_record");
        cursor.Pending=null;
        if(!Short.IsMatch(rid??"")||last.S("response_id")!=rid||last.S("thread_id")!=thread||!Short.IsMatch(last.S("turn_id")??""))return;
        var compactId=s.Id("response",rid);var parentId=s.Id("turn",thread+"/"+last.S("turn_id"));
        // The embedded record repeats the same usage. Never charge it twice.
        if(s.Get(compactId).S("parent")==null)
          Observe(thread,chat,Row.Of("type","token_usage_record","timestamp",item.S("timestamp"),"payload",last),cursor);
        if(s.Get(compactId).S("parent")!=parentId)return;
        cursor.Pending=compactId;cursor.Parent=parentId;cursor.At=at;
        s.Put(Row.Of("id",compactId,"compact",1,"ctx_before",cursor.Size,"ctx_limit",cursor.Limit,"window_no",p.N("window_number")));
        cursor.Size=null;return;
      }
      if(item.S("type")=="event_msg"&&p.S("type")=="token_count"){
        var info=p.Sub("info");var gauge=info.Sub("last_token_usage");var total=gauge.N("total_tokens");
        if(total==null)return;
        // A zero-input, zero-output reset is a context gauge, never billable usage.
        if(cursor.Pending!=null&&at>=cursor.At&&total>0&&gauge.N("input_tokens")==0&&gauge.N("output_tokens")==0)
          s.Put(Row.Of("id",cursor.Pending,"ctx_after",total));
        cursor.Size=total;cursor.Limit=info.N("model_context_window");return;
      }
      if(!Short.IsMatch(p.S("turn_id")??""))return;
      string id=s.Id("turn",thread+"/"+p.S("turn_id"));string type=item.S("type");
      Row ctx;
      if(type=="turn_context"){
        var settings=p.Sub("collaboration_mode").Sub("settings");
        ctx=Row.Of("effort_turn",Stats.Pick(true,p.S("effort"),p.S("reasoning_effort"),settings.S("reasoning_effort")),
          "tier_turn",Stats.Pick(false,p.S("service_tier"),p.S("serviceTier"),settings.S("service_tier")),"context",Stats.Name(p.S("model")));
        contexts[id]=ctx;
        if(s.Get(id).Count>0)s.Put(Row.Of("id",id,"effort_turn",ctx["effort_turn"],"tier_turn",ctx["tier_turn"]));
        if(contexts.Count>8192)contexts.Remove(contexts.Keys.First());
        return;
      }
      if(!contexts.TryGetValue(id,out ctx))ctx=new Row();
      var old=s.Get(id);
      var parent=Row.Of("id",id,"chat",chat,"kind","turn","effort_turn",ctx.S("effort_turn"),"tier_turn",ctx.S("tier_turn"));
      if(type=="event_msg"){
        var sig=p.S("type");
        if(sig=="item_completed"&&p.Sub("item").S("type")=="ContextCompaction"){
          long? start=p.N("started_at_ms"),end=p.N("completed_at_ms");
          if(cursor.Pending!=null&&id==cursor.Parent&&start>=s.Floor&&start<=cursor.At&&cursor.At<=end&&end<=s.Now()+300000)
            s.Put(Row.Of("id",cursor.Pending,"item_start",start,"item_finish",end));
          cursor.Pending=null;return;
        }
        if(sig=="task_started"){
          cursor.Pending=null;
          parent["state"]=old.N("finish")!=null?old.S("state"):"live";
          parent["start"]=Ms(p.N("started_at"))??at;
        }else if(sig=="task_complete"||sig=="turn_aborted"){
          cursor.Pending=null;parent["ttft_ms"]=p.N("time_to_first_token_ms");
          parent["state"]=sig=="task_complete"?"done":"stopped";
          parent["start"]=Ms(p.N("started_at"));parent["finish"]=Ms(p.N("completed_at"))??at;
        }else if(sig=="model_rerouted"){
          parent["start"]=old.N("start")??at;parent["state"]=old.S("state")??"unknown";
          parent["routed"]=1;parent["requested"]=Stats.Name(p.S("from_model"));parent["actual"]=Stats.Name(p.S("to_model"));
        }else return;
        s.Put(parent);return;
      }
      if(type!="token_usage_record"||thread!=p.S("thread_id")||!Short.IsMatch(p.S("response_id")??""))return;
      cursor.Pending=null;
      if(old.Count==0){parent["state"]="unknown";parent["finish"]=at;s.Put(parent);}
      var cid=s.Id("response",p.S("response_id"));var prior=s.Get(cid);var u=p.Sub("usage");
      s.Put(Row.Of("id",cid,"chat",chat,"parent",id,"kind","call","state","done","requested",prior.S("requested")??Stats.Name(p.S("model")),
        "context",ctx.S("context"),"effort_turn",ctx.S("effort_turn"),"tier_turn",ctx.S("tier_turn"),
        "effort_request",prior.S("effort_request")??Stats.Pick(true,p.S("reasoning_effort"),p.Sub("reasoning").S("effort")),
        "tier_request",prior.S("tier_request")??Stats.Pick(false,p.S("requested_service_tier")),
        "tier_report",prior.S("tier_report")??Stats.Pick(false,p.S("service_tier")),
        "finish",prior.Yes("wire")?(prior.N("finish")??at):at,"inp",u.N("input_tokens"),"out",u.N("output_tokens"),
        "cache",u.N("cached_input_tokens"),"writes",u.N("cache_write_input_tokens"),"reason",u.N("reasoning_output_tokens")));
      if(UsageObserved!=null)UsageObserved(p.S("response_id"),cid,at);
    }
  }
}
