using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Coroxy;

// Loopback only. The fixture proxy rejects every other process.
static class Diagnostics {
    public static int Test(){
        Proxy.Prepare();
        using var s=new Stats(":memory:",new byte[32]);
        var sink=new Collector(s);
        using var server=new TcpListener(IPAddress.Loopback,0);
        server.Start();
        int port=((IPEndPoint)server.LocalEndpoint).Port;
        using var proxy=new Proxy(s,sink,port);
        bool live=false;
        void Wait(Func<bool> completed){
            long start=Stats.Time();
            while(!completed()){
                if(Stats.Time()-start>30000)throw new IOException("loopback test timeout");
                proxy.Tick();Thread.Sleep(40);
                if(s.Db.One("select count(*) n from events where state='live'").N("n")>0)live=true;
            }
        }
        Wait(()=>proxy.Ready);
        using var client=new HttpClient(new SocketsHttpHandler{
            Proxy=new WebProxy("http://127.0.0.1:"+proxy.Port,false),AllowAutoRedirect=false
        }){Timeout=TimeSpan.FromSeconds(6)};
        void Request(bool chat,bool compact=false){
            live=false;
            string url="http://127.0.0.1:"+port+(chat?"/backend-api/f/conversation":"/backend-api/codex/responses");
            string id=compact?"local-test-2":"local-test-1";
            var item=compact?"compaction_trigger":"compaction";
            string request="{\"model\":\"gpt-6.3-astra\",\"reasoning\":{\"effort\":\"high\"},\"service_tier\":\"priority\",\"input\":[{\"type\":\""+item+"\",\"text\":\"SYNTHETIC_TEST_ONLY\"}]}";
            string first=chat?"{\"message\":{\"author\":{\"role\":\"assistant\"},\"metadata\":{\"model_slug\":\"gpt-6-2\"}}}":
                "{\"type\":\"response.created\",\"response\":{\"id\":\""+id+"\",\"model\":\"gpt-6.3-astra\",\"service_tier\":\"auto\"}}";
            string finish=chat?"{\"type\":\"message_stream_complete\"}":
                "{\"type\":\"response.completed\",\"response\":{\"id\":\""+id+"\",\"model\":\"gpt-6.3-astra\",\"service_tier\":\"fast\",\"usage\":{\"input_tokens\":2000,\"output_tokens\":70,\"input_tokens_details\":{\"cached_tokens\":400,\"cache_write_tokens\":0}}}}";
            first="data: "+first+"\n\n";finish="data: "+finish+"\n\ndata: [DONE]\n\n";
            if(!chat){
                string coverage=compact?"missing_harness_boundary":"complete";
                finish="data: {\"type\":\"responsesapi.websocket_timing\",\"timing_metrics\":{\"response_id\":\""+id+
                    "\",\"timing_scope\":\"logical_turn\",\"num_engine_calls\":42,\"critical_path\":{\"scope\":\"response\",\"coverage\":\""+
                    coverage+"\",\"engine_wall_ms\":250.125,\"num_engine_calls\":1}}}\n\n"+finish;
            }
            var reply=Task.Run(async ()=>{
                using var peer=await server.AcceptTcpClientAsync();
                using var io=peer.GetStream();
                using var reader=new StreamReader(io,Encoding.ASCII,false,1024,true);
                while((await reader.ReadLineAsync()) is string line&&line!=""){}
                if(await reader.ReadBlockAsync(new char[request.Length],0,request.Length)!=request.Length)throw new IOException("short test request");
                await io.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n"+first));
                await Task.Delay(500);
                await io.WriteAsync(Encoding.ASCII.GetBytes(finish));
            });
            var received=client.PostAsync(url,new StringContent(request,Encoding.UTF8,"application/json"));
            Wait(()=>received.IsCompleted);
            using var response=received.GetAwaiter().GetResult();
            if(!response.IsSuccessStatusCode||response.Content.ReadAsStringAsync().Result!=first+finish)throw new IOException("stream changed");
            reply.GetAwaiter().GetResult();
            string kind=chat?"turn":"call";
            Wait(()=>s.Db.One("select state from events where kind=? and compact=?",kind,compact?1:0).S("state")=="done");
            var row=s.Db.One("select * from events where kind=? and compact=?",kind,compact?1:0);
            if(!live||row.N("start")>=row.N("finish")||row.Values.Contains("SYNTHETIC_TEST_ONLY"))throw new IOException("timing or redaction");
            if(!chat&&(row.S("tier_report")!="fast"||row.S("effort_request")!="high"||Convert.ToDouble(row.Get("cost"))!=.03152))throw new IOException("usage mismatch");
            if(!chat&&(compact?row.N("engine_us")!=null:row.N("engine_us")!=250125||row.N("engine_calls")!=1))throw new IOException("engine time mismatch");
            if(chat&&row.Get("cost")!=null)throw new IOException("unexpected chat cost");
        }
        Request(false);Request(false,true);Request(true);
        Console.WriteLine("PASS Coroxy | bundled mitmdump | single forward proxy | Codex + ChatGPT SSE | compaction, engine timing, Fast, cost and privacy");
        return 0;
    }
    public static string Demo(){
        var dir=Directory.CreateTempSubdirectory("coroxy-preview-");string db=Path.Combine(dir.FullName,"demo.sqlite");
        using var s=new Stats(db,new byte[32]);
        var projects=new[]{"개발 도구","데이터 분석","일반 채팅","고객 지원","디자인 시스템","연구 자료"};
        var labels=new[]{"API 응답 시간 점검","작업 대기열 예외 처리","지난달 통계 요약","문장 표현 다듬기","메뉴 구성 검토","검색 인덱스 구축","결제 단계 확인","버전 호환성 확인","모니터링 대시보드","설계 초안","데이터 정리","코드 리뷰 요청"};
        for(int i=0;i<32;i++){
            int j=i%labels.Length;var chat=s.Id("chat",j.ToString());var project=projects[j<2?0:j==3?2:j%projects.Length];
            bool isChat=j==3;var turn=s.Id("turn",i.ToString());long start=s.Now()-32000-i*285000;
            s.Chat(chat,isChat?"ChatGPT":"Codex",project,s.Id("group",project),labels[j]);
            s.Put(Row.Of("id",turn,"chat",chat,"kind","turn","state",i==0?"live":i==6?"stopped":"done","wire",isChat?1:0,"start",start,"finish",i==0?null:(long?)(start+3846+i*273),"actual",isChat?"gpt-6-2":null));
            if(isChat)continue;
            for(int k=0;k<i%3+1;k++){
                string model=i%3==0?"gpt-6.2-sol":"gpt-6.3-astra";var effort=new[]{"xhigh","medium","max","low","high"}[i%5];
                s.Put(Row.Of("id",s.Id("response",i+"-"+k),"parent",turn,"chat",chat,"kind","call","state","done","wire",1,
                  "start",start+k*1050,"first",start+120+k*1050,"finish",start+998+k*1050,"inp",4650+i*1020,"out",33+i*4,"cache",3400,"writes",0,"reason",i*2,
                  "requested",i==4?"gpt-6.2-sol":model,"actual",model,"tier_request",i%7==1?"default":"priority","tier_report",i%7==6||i%7==1?"default":i%7==5?null:"fast",
                  "effort_turn",effort,"effort_report",i%7==2?null:effort,"engine_us",670000+i*9400));
            }
            if(i%10==0)s.Put(Row.Of("id",s.Id("response","compact-"+i),"parent",turn,"chat",chat,"kind","call","state","done",
                "compact",1,"start",start+3200,"finish",start+29300,"inp",239000,"out",2785,"cache",230101,"writes",0,
                "requested","gpt-6.3-astra","ctx_before",240111,"ctx_after",24110));
        }
        return db;
    }
}
