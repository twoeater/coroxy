using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.IO;
using System.Security.Cryptography;

namespace Coroxy {
  sealed class Stats:IDisposable {
    public readonly Sql Db;
    public readonly byte[] Key;
    public readonly Func<long> Now;
    public long Floor,Revision;
    public static long Time(){return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();}
    public static long Cutoff(long ms){
      var d=DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;
      return new DateTimeOffset(new DateTime(d.Year,d.Month,1).AddMonths(-3)).ToUnixTimeMilliseconds();
    }
    public static byte[] Identity(string folder){
      string file=Path.Combine(folder,"identity.bin");
      if(!File.Exists(file)){
        byte[] b=new byte[32];
        using(var rng=RandomNumberGenerator.Create())rng.GetBytes(b);
        using(var f=File.Open(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))f.Write(b,0,b.Length);
      }
      if((File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0||new FileInfo(file).Length!=32)throw new IOException("Identity");
      return File.ReadAllBytes(file);
    }
    public static string Hex(byte[] bytes){return BitConverter.ToString(bytes).Replace("-","").ToLowerInvariant();}
    public string Id(string kind,string raw){
      using(var h=new HMACSHA256(Key))return Hex(h.ComputeHash(Encoding.UTF8.GetBytes(kind+":"+raw))).Substring(0,32);
    }
    public static bool Valid(string id){return id!=null&&Regex.IsMatch(id,@"\A[a-f0-9]{32}\z");}
    public static string Name(string s){
      return s!=null&&Regex.IsMatch(s,@"\A(?:auto|default|(?:gpt-|chatgpt-|o[0-9]|codex|openai-)[a-zA-Z0-9_.:-]{0,80})\z")?s:null;
    }
    public static string Title(string s){
      if(String.IsNullOrWhiteSpace(s)||s.Length>90||Regex.IsMatch(s,@"[\x00-\x1f\x7f\u202a-\u202e\u2066-\u2069]|https?://|[a-z]:\\|sk-[\w-]{10}|bearer\s|[\w.+-]+@[\w.-]+",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))return null;
      s=s.Trim();return s.Length<=72?s:s.Substring(0,Char.IsHighSurrogate(s[71])?71:72);
    }
    static readonly string[] efforts="none minimal low medium high xhigh max ultra persistent light standard extended heavy".Split(' ');
    static readonly string[] tiers="auto default standard priority fast ultrafast flex batch off".Split(' ');
    public static string Pick(bool effort,params string[] values){
      foreach(string s in values)if(s!=null&&s.Length<20&&(effort?efforts:tiers).Contains(s.ToLowerInvariant()))return s.ToLowerInvariant();
      return null;
    }
    static readonly Dictionary<string,decimal[]> rates=new Dictionary<string,decimal[]> {
      {"gpt-6-astra",new decimal[]{10,1,50,20,2,75}},{"gpt-6.2-astra",new decimal[]{8,.4m,40,16,.8m,60}},
      {"gpt-6.3-astra",new decimal[]{8,.4m,40,16,.8m,60}},{"gpt-6.2-sol",new decimal[]{2,.1m,10,4,.2m,15}},
      {"gpt-6.1-terra",new decimal[]{1,.05m,5,2,.1m,7.5m}},{"gpt-6-luna",new decimal[]{.1m,.01m,.5m,.2m,.02m,.75m}}
    };
    public static double? Price(Row r){
      string id=r.S("actual")??r.S("requested")??r.S("context");
      var input=r.N("inp");var cache=r.N("cache");var output=r.N("out");
      if(r.Yes("conflict")||id==null||!rates.ContainsKey(id)||input==null||cache==null||cache>input||output==null||r.N("writes")!=0)return null;
      var v=rates[id];int k=input>272000?3:0;
      var tier=r.S("tier_report");
      if(tier==null||tier=="auto")tier=r.S("tier_request")??r.S("tier_turn");
      decimal factor=1;
      if(tier=="fast"||tier=="priority")factor=2;
      if(tier=="batch"||tier=="flex")factor=.5m;
      if(tier=="ultrafast"){
        if(id!="gpt-6.2-astra"&&id!="gpt-6.2-sol")return null;
        factor=(r.N("start")??r.N("finish")??0)>=new DateTimeOffset(2027,3,1,8,0,0,TimeSpan.Zero).ToUnixTimeMilliseconds()?6:3;
      }
      return (double)Math.Round(((input.Value-cache.Value)*v[k]+cache.Value*v[k+1]+output.Value*v[k+2])*factor/1000000m,8,MidpointRounding.AwayFromZero);
    }
    public static readonly string[] Modes="effort_request effort_report effort_turn tier_request tier_report tier_turn".Split(' ');
    static readonly string[] Metrics="compact engine_us engine_calls ttft_ms item_start item_finish ctx_before ctx_after ctx_limit window_no".Split(' ');
    static readonly string[] Fields="id parent chat kind state start finish first requested actual routed inp out cache writes reason wire conflict cost heading context phase".Split(' ').Concat(Modes).Concat(Metrics).ToArray();
    static readonly string Insert="INSERT OR REPLACE INTO events("+String.Join(",",Fields)+") VALUES("+String.Join(",",Fields.Select(x=>"?"))+")";
    static readonly string[] Counts="inp out cache writes reason".Split(' ');
    static readonly string[] States="live done error stopped lost unknown partial".Split(' ');
    // Preserve source state and timestamps. Late completion, usage or a linked
    // call immediately takes precedence over the missing-end inference.
    const string DisplayState=@"CASE WHEN e.kind='turn' AND c.app='Codex' AND e.state='live'
      AND e.wire=0 AND e.finish IS NULL AND e.first IS NULL AND e.ttft_ms IS NULL
      AND e.actual IS NULL AND e.inp IS NULL AND e.out IS NULL
      AND EXISTS (SELECT 1 FROM missing_ends g WHERE g.id=e.id)
      AND NOT EXISTS (SELECT 1 FROM events a WHERE a.parent=e.id)
      THEN 'lost' ELSE e.state END AS state";
    internal static void EnsurePresentation(Sql db){
      db.Run("CREATE TABLE IF NOT EXISTS missing_ends(id TEXT PRIMARY KEY)");
      var sql="CREATE VIEW presentation AS SELECT "+String.Join(",",Fields.Select(k=>k=="state"?DisplayState:"e."+k))+
        ",c.app,c.project,c.groupkey,c.label,e.state AS recorded_state FROM events e JOIN chats c ON c.id=e.chat";
      if(db.One("SELECT sql FROM sqlite_master WHERE type='view' AND name='presentation'").S("sql")==sql)return;
      db.Run("DROP VIEW IF EXISTS presentation");
      db.Run(sql);
    }
    internal static bool SyncMissingEnds(Sql db,HashSet<string> ids){
      var old=new HashSet<string>(db.Query("SELECT id FROM missing_ends").Select(r=>r.S("id")));
      if(old.SetEquals(ids))return false;
      foreach(string id in old.Except(ids))db.Run("DELETE FROM missing_ends WHERE id=?",id);
      foreach(string id in ids.Except(old))db.Run("INSERT INTO missing_ends VALUES(?)",id);
      return true;
    }
    public Stats(string path,byte[] key,Func<long> clock=null){
      Key=key;Now=clock??Time;Revision=Now();
      Db=new Sql(path);
      try{
        Db.Run("PRAGMA journal_mode=WAL");Db.Run("PRAGMA synchronous=NORMAL");
        Db.Run("PRAGMA secure_delete=ON");Db.Run("PRAGMA temp_store=MEMORY");
        Db.Transaction(delegate{
          Db.Run("CREATE TABLE IF NOT EXISTS chats(id TEXT PRIMARY KEY,app TEXT NOT NULL,project TEXT NOT NULL,groupkey TEXT NOT NULL,label TEXT)");
          Db.Run("CREATE TABLE IF NOT EXISTS events(id TEXT PRIMARY KEY,parent TEXT,chat TEXT NOT NULL,kind TEXT NOT NULL,state TEXT NOT NULL,start INTEGER,finish INTEGER,first INTEGER,requested TEXT,actual TEXT,routed INTEGER DEFAULT 0,inp INTEGER,out INTEGER,cache INTEGER,writes INTEGER,reason INTEGER,wire INTEGER DEFAULT 0,conflict INTEGER DEFAULT 0,cost REAL,heading TEXT,context TEXT)");
          var fields=Db.Query("PRAGMA table_info(events)").Select(x=>x.S("name")).ToList();
          foreach(var col in Modes.Concat(new[]{"phase"}))if(!fields.Contains(col))Db.Run("ALTER TABLE events ADD COLUMN "+col+" TEXT");
          foreach(var col in Metrics)if(!fields.Contains(col))Db.Run("ALTER TABLE events ADD COLUMN "+col+" INTEGER");
          Db.Run("CREATE INDEX IF NOT EXISTS events_turn ON events(parent)");
          Db.Run("CREATE INDEX IF NOT EXISTS events_time ON events(start,finish)");
          Db.Run("CREATE INDEX IF NOT EXISTS events_chat ON events(chat)");
          Db.Run("CREATE TABLE IF NOT EXISTS health(k TEXT PRIMARY KEY,v TEXT)");
          EnsurePresentation(Db);
          Db.Run("UPDATE events SET state='lost' WHERE state='live'");Db.Run("DELETE FROM health");
        });
        Prune();
      }catch{Db.Dispose();throw;}
    }
    public void Health(string k,object v){Db.Run("INSERT OR REPLACE INTO health VALUES(?,?)",k,Convert.ToString(v,CultureInfo.InvariantCulture));}
    public void Prune(){
      long floor=Cutoff(Now());if(floor==Floor)return;
      Db.Transaction(delegate{
        Db.Run("DELETE FROM events WHERE coalesce(start,finish,0) < ?",floor);
        Db.Run("DELETE FROM missing_ends WHERE NOT EXISTS(SELECT 1 FROM events WHERE events.id=missing_ends.id)");
        Db.Run("DELETE FROM chats WHERE NOT EXISTS(SELECT 1 FROM events WHERE chat=chats.id)");
        Db.Run("UPDATE events SET parent=NULL WHERE parent IS NOT NULL AND NOT EXISTS(SELECT 1 FROM events p WHERE p.id=events.parent)");
      });
      Floor=floor;Revision++;Db.Run("PRAGMA wal_checkpoint(TRUNCATE)");
    }
    public void Chat(string id,string app,string project,string group,string label){
      if(!Valid(id)||!Valid(group)||(app!="Codex"&&app!="ChatGPT"))return;
      if(Db.Run("INSERT INTO chats VALUES(?,?,?,?,?) ON CONFLICT(id) DO UPDATE SET project=excluded.project,groupkey=excluded.groupkey,label=coalesce(excluded.label,chats.label) WHERE chats.project IS NOT excluded.project OR chats.groupkey IS NOT excluded.groupkey OR (excluded.label IS NOT NULL AND chats.label IS NOT excluded.label)",id,app,Title(project)??app,group,Title(label))>0)Revision++;
    }
    public Row Get(string id){return Db.One("SELECT * FROM events WHERE id=?",id);}
    public void Put(Row change){
      var id=change.S("id");if(!Valid(id))return;
      var old=Get(id);var row=new Row(old);
      foreach(var k in Fields)if(change.Get(k)!=null)row[k]=change[k];
      foreach(var k in Modes)row[k]=Pick(k.StartsWith("effort_"),change.S(k),old.S(k));
      if(!Valid(row.S("chat"))||(row.S("kind")!="turn"&&row.S("kind")!="call")||(row.S("parent")!=null&&!Valid(row.S("parent"))))return;
      if(old.S("parent")!=null&&change.S("parent")!=old.S("parent")){
        if(change.S("parent")!=null)row["conflict"]=1L;
        row["parent"]=old["parent"];row["chat"]=old["chat"];
      }
      if(old.S("state")=="done"&&change.S("state")=="live")row["state"]="done";
      foreach(var k in new[]{"start","finish","first"}.Concat(Counts).Concat(Metrics))row[k]=row.N(k);
      long at=row.N("start")??row.N("finish")??0;
      if(at<Floor||at>Now()+300000)return;
      foreach(var k in new[]{"actual","requested","context"})row[k]=Name(row.S(k));
      row["heading"]=Title(row.S("heading"));
      if(!States.Contains(row.S("state")))row["state"]="unknown";
      foreach(var k in new[]{"wire","routed","conflict"})row[k]=row.Yes(k)?1L:0L;
      row["compact"]=row.S("kind")=="call"&&(old.Yes("compact")||change.Yes("compact"))?1L:0L;
      if(!new[]{"commentary","final_answer","tool"}.Contains(row.S("phase")))row["phase"]=old.S("phase");
      if(old.S("phase")=="final_answer")row["phase"]="final_answer";
      if(row.N("engine_us")==0)row["engine_us"]=null;
      if(row.S("kind")=="call"){
        foreach(var k in Counts)if(old.N(k)!=null&&change.N(k)!=null&&old.N(k)!=change.N(k))row["conflict"]=1L;
        if(old.S("actual")!=null&&change.S("actual")!=null&&old.S("actual")!=change.S("actual"))row["conflict"]=1L;
      }
      if(row.N("finish")<row.N("start")){row["conflict"]=1L;row["start"]=null;}
      row["cost"]=row.S("state")=="done"&&row.S("kind")=="call"?Price(row):null;
      if(Fields.All(k=>Object.Equals(old.Get(k),row.Get(k))))return;
      Db.Run(Insert,Fields.Select(k=>row.Get(k)).ToArray());Revision++;
    }
    public void Dispose(){Db.Dispose();}
  }
}
