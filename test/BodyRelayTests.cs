using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using Coroxy.Probe;

static class BodyRelayTests {
    static void Check(bool ok,string reason) { if(!ok)throw new Exception(reason); }
    static void Write(Stream s,string text) {
        var data=Encoding.UTF8.GetBytes(text);
        s.Write(data,0,data.Length);
    }
    static string Header(Stream s) {
        var data=new StringBuilder();
        while(data.Length<4096) {
            int b=s.ReadByte();
            if(b<0)break;
            data.Append((char)b);
            if(data.ToString().EndsWith("\r\n\r\n"))return data.ToString();
        }
        throw new IOException("Incomplete test header");
    }
    static string Request(int port,string host,string method,string path,string body) {
        using(var tcp=new TcpClient("127.0.0.1",port)) {
            tcp.ReceiveTimeout=15000;
            var link=tcp.GetStream();
            Write(link,"CONNECT "+host+":443 HTTP/1.1\r\nHost: "+host+":443\r\n\r\n");
            Check(Header(link).StartsWith("HTTP/1.1 200"),"CONNECT to local viewer failed");
            using(var tls=new SslStream(link)) {
                tls.AuthenticateAsClient(host,null,SslProtocols.Tls12,false);
                Write(tls,method+" "+path+"?test=PRIVATE_TEST HTTP/1.1\r\nHost: "+host+"\r\n"+
                    "Authorization: Bearer PRIVATE_TEST\r\nContent-Type: application/json\r\nConnection: close\r\n"+
                    "Content-Length: "+Encoding.UTF8.GetByteCount(body)+"\r\n\r\n"+body);
                Check(Header(tls).Contains("200"),"Expected synthetic response");
                return new StreamReader(tls,Encoding.UTF8).ReadToEnd();
            }
        }
    }
    static int Main(string[] args) {
        try { Test(args.Length>0 && args[0]=="full", args.Length>1 && args[1]=="reload"); return 0; }
        catch(Exception e) {
            Console.Error.WriteLine(e.GetType().Name+" "+e.Message);
            return 1;
        }
    }
    static void Test(bool full,bool reload) {
        int pid=Process.GetCurrentProcess().Id;
        string log=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"metadata.log");
        var visible=new List<string>();
        using(var viewer=new BodyRelay(full)) {
            viewer.Start();
            if(reload) {
                string folder=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,full?"body-full":"body");
                Thread.Sleep(1400);
                File.SetLastWriteTimeUtc(Path.Combine(folder,"next.tmp"),DateTime.UtcNow);
                File.Replace(Path.Combine(folder,"next.tmp"),Path.Combine(folder,"console_body.py"),null);
                Thread.Sleep(2600);
                Check(viewer.Alive,"Viewer stopped during update");
            }
            using(var proxy=new ConnectMiddleware(0,p=>p==pid?(full?"ChatGPT":"Codex"):null,
                    (tag,msg)=>File.AppendAllText(log,tag+" "+msg+"\n"),viewer:viewer.Port,full:full)) {
                proxy.Start();
                string body=@"{""model"":""gpt-test"",""input"":[{""role"":""developer"",""content"":""PRIVATE_TEST""},{""role"":""user"",""content"":""질문 샘플""}],""instructions"":""PRIVATE_TEST""}";
                string response=Request(proxy.Port,"chatgpt.com","POST","/backend-api/codex/responses",body);
                Check(response.Contains("응답 샘플")&&response.Contains("PRIVATE_TEST"),"Response was modified");
                if(full) {
                    Request(proxy.Port,"chatgpt.com","POST","/api/auth/session","{\"value\":\"PRIVATE_TEST\"}");
                    Request(proxy.Port,"chatgpt.com","GET","/backend-api/conversation/conv-test-42","");
                    Request(proxy.Port,"desktop.chatgpt.com","PATCH","/backend-api/conversation/conv-test-42",
                        "{\"title\":\"새 제목\",\"metadata\":{\"new_flag\":true},\"sessionToken\":\"PRIVATE_TEST\"}");
                    Request(proxy.Port,"ws.chatgpt.com","PATCH","/notification","{\"content\":\"테스트 완료\"}");
                    Check(proxy.DesktopTunnels==5,"Missing desktop tunnel diagnostics");
                }
                else Check(proxy.DesktopTunnels==0,"Codex counted as ChatGPT");
                for(int i=0;i<100;i++) {
                    viewer.Display(visible.Add);
                    if(full ? visible.Count(s=>s.Contains("업데이트 완료"))==2 :
                       visible.Any(s=>s.Contains("RES WS")&&s.Contains("스트림 샘플")))break;
                    Thread.Sleep(25);
                }
                Check(visible.Any(s=>s.Contains("REQ JSON")&&s.Contains("질문 샘플")),"No request body");
                Check(visible.Any(s=>s.Contains("RES JSON")&&s.Contains("응답 샘플")),"No response body");
                Check(visible.Any(s=>s.Contains("RES SSE")&&s.Contains("스트림 샘플")),"No compressed SSE body");
                Check(visible.Any(s=>s.Contains("RES SSE")&&s.Contains("두번째 조각")),"No ChatGPT compact delta");
                Check(visible.Any(s=>s.Contains("REQ WS")&&s.Contains("웹소켓 질문")),"No WebSocket request");
                Check(visible.Any(s=>s.Contains("RES WS")&&s.Contains("스트림 샘플")),"No WebSocket response");
                Check(!visible.Any(s=>s.Contains("PRIVATE_TEST")),"Unexpected sensitive console field");
                if(full) {
                    Check(visible.Any(s=>s.Contains("event: custom.stream") && s.Contains("id: test-id")),"Missing SSE fields");
                    Check(visible.Any(s=>s.Contains("알 수 없는 필드")),"Unknown patch dropped");
                    Check(visible.Any(s=>s.Contains("RES WS") && s.Contains("time_to_first_token") &&
                          s.Contains("42") && s.Contains("visible")),"Missing nested WebSocket fields");
                    Check(!visible.Any(s=>s.Contains("\x1b")),"Raw terminal escape");
                    Check(visible.Any(s=>s.Contains("visible-reply")),"WS message state was not reset");
                    Check(visible.Count(s=>s.Contains("RES NDJSON"))==2,"Missing NDJSON");
                    Check(!visible.Any(s=>s.Contains("/api/auth")),"Auth endpoint displayed");
                    Check(visible.Any(s=>s.Contains("GET chatgpt.com/backend-api/conversation/conv-test-42")),"Missing session GET");
                    Check(visible.Any(s=>s.Contains("항목0\"")&&s.Contains("항목40\"")&&s.Contains("이전 대화")),"Array truncated");
                    Check(visible.Sum(s=>s.Count(c=>c=='힣'))==2200000 && visible.Any(s=>s.Contains("끝표식")),"Body truncated");
                    Check(visible.Any(s=>s.Contains("새 제목")&&s.Contains("new_flag")),"Missing patch body");
                    Check(visible.Any(s=>s.Contains("테스트 완료")) && visible.Count(s=>s.Contains("업데이트 완료"))==2,
                          "Missing desktop or WS host");
                }
                viewer.Toggle();
                Check(!viewer.Enabled,"Toggle did not pause");
                proxy.ReportTraffic();
            }
        }
        var stats=File.ReadAllText(log);
        Check(stats.Contains("CONNECT")&&stats.Contains("TLS"),"Missing transport counters");
        foreach(string marker in new[]{"PRIVATE_TEST","샘플","BODY","웹소켓 질문","gpt-test","/backend-api","conv-test-42","끝표식","새 제목","힣"})
            Check(!stats.Contains(marker),"Content in log");
        Console.WriteLine("PASS "+(full?"full sessions, large GET, PATCH, NDJSON, ":"")+"local TLS, request, response, fragmented gzip SSE, WS, redaction, metadata-only file");
    }
}
