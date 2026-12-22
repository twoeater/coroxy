using System;
using System.Linq;
using System.Collections.Generic;

namespace Coroxy {
  sealed class Collector {
    readonly Stats s;
    readonly Dictionary<string,int> counts=new Dictionary<string,int>();
    readonly Dictionary<string,string> projects=new Dictionary<string,string>();
    readonly Dictionary<string,Row> pendingTiming=new Dictionary<string,Row>();
    public Collector(Stats stats){s=stats;}
    public void Count(string name){
      int n;counts.TryGetValue(name,out n);counts[name]=n+1;s.Health(name,n+1);
    }
    public void Feed(Row e){
      var type=e.S("type");var id=e.S("ref");long at=e.N("at")??0;
      if(type=="quota"){
        string bucket=e.S("bucket");
        if((bucket!="primary"&&bucket!="secondary")||at<s.Floor||at>s.Now()+300000||!(e.N("basis_points")<=10000))return;
        s.Health(bucket+"Pct",e.N("basis_points"));s.Health(bucket+"Minutes",e.N("minutes"));s.Health(bucket+"Reset",e.N("reset"));
        return;
      }
      if(new[]{"gap","denied","tlsClientError","tlsServerError"}.Contains(type)){Count(type);return;}
      if((type!="chat"&&type!="call")||!Stats.Valid(id)||at<s.Floor||at>s.Now()+300000)return;
      var old=s.Get(id);
      string signal=e.S("state");
      if(!new[]{"live","done","error","stopped","lost","partial"}.Contains(signal))signal=null;
      if(type=="call"&&old.Count==0&&signal==null&&e.N("engine_us")>0){
        if(pendingTiming.Count>=128)pendingTiming.Remove(pendingTiming.Keys.First());
        pendingTiming[id]=Row.Of("engine_us",e.N("engine_us"),"engine_calls",e.N("engine_calls"),"at",at);
        return;
      }
      if(old.Count==0&&(signal==null||(type=="chat"&&signal!="live")))return;
      string status=signal??old.S("state");
      var row=Row.Of("id",id,"wire",1,"requested",Stats.Name(e.S("requested")),"actual",Stats.Name(e.S("actual")));
      foreach(string k in Stats.Modes)if(!k.EndsWith("_turn"))row[k]=e.S(k);
      if(e.Yes("first")&&old.N("first")==null)row["first"]=at;
      if(type=="chat"){
        var chat=Stats.Valid(e.S("conversation"))?e.S("conversation"):old.S("chat")??s.Id("chat-new",id);
        if(Stats.Valid(e.S("project")))projects[id]=e.S("project");
        string project;
        var main=s.Id("default","ChatGPT");
        if(!projects.TryGetValue(id,out project))project=s.Db.One("SELECT groupkey FROM chats WHERE id=?",chat).S("groupkey")??main;
        var alias=old.Count!=0&&old.S("chat")!=chat?s.Db.One("SELECT label FROM chats WHERE id=?",old.S("chat")).S("label"):null;
        s.Chat(chat,"ChatGPT",project==main?"일반 채팅":"프로젝트 "+project.Substring(0,6),project,Stats.Title(e.S("label"))??alias);
        row["chat"]=chat;row["kind"]="turn";row["state"]=status;
        row["heading"]=Stats.Title(e.S("heading"));row["start"]=old.N("start")??at;
        if(e.Yes("routed"))row["routed"]=1;
        if(status!="live"){row["finish"]=old.N("finish")??at;projects.Remove(id);}
        if(signal=="live")Count("chatCount");
      }else{
        var chat=old.S("chat");
        if(chat==null){chat=s.Id("default","unbound");s.Chat(chat,"Codex","연결 대기",chat,"세션 미확인 호출");}
        row["chat"]=chat;row["kind"]="call";
        if(e.Yes("compact"))row["compact"]=1;
        if(e.N("request_start")>=s.Floor&&e.N("request_start")<=at)row["start"]=e.N("request_start");
        row["phase"]=e.S("phase");
        Row timing;
        if(pendingTiming.TryGetValue(id,out timing)){
          pendingTiming.Remove(id);
          if(timing.N("at")<s.Floor)timing=null;
        }
        if(e.N("engine_us")>0)timing=e;
        if(timing!=null){row["engine_us"]=timing.N("engine_us");row["engine_calls"]=timing.N("engine_calls");}
        if(signal=="live"){row["start"]=old.N("start")??row.N("start")??at;if(!old.Yes("wire"))Count("callCount");}
        if(status!="live"&&signal!=null)row["finish"]=at;
        if(signal!=null)row["state"]=old.S("state")=="done"&&signal=="lost"?"done":status;
        foreach(string k in new[]{"inp","out","cache","writes","reason"})row[k]=e.N(k);
      }
      s.Put(row);s.Health(type+"Last",at);
    }
  }
}
