using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Coroxy.Probe;

static class ProxyProbeTests {
    static void Check(bool ok,string reason) { if (!ok) throw new Exception(reason); }
    static string ReadHeader(NetworkStream stream) {
        var text=new StringBuilder();
        while (text.Length<1024) {
            int b=stream.ReadByte();
            if (b<0) break;
            text.Append((char)b);
            if (text.ToString().EndsWith("\r\n\r\n")) return text.ToString();
        }
        throw new Exception("Missing HTTP response");
    }
    static TcpClient Dial(int port,string line) {
        var c=new TcpClient();
        c.ReceiveTimeout=4000;
        c.Connect(IPAddress.Loopback,port);
        var data=Encoding.ASCII.GetBytes(line+"\r\nHost: chatgpt.com:443\r\nX-Test: NEVER_LOG_76\r\n\r\n");
        c.GetStream().Write(data,0,data.Length);
        return c;
    }
    static void AssertBlocked(int port,string line) {
        using (var c=Dial(port,line))
            Check(ReadHeader(c.GetStream()).StartsWith("HTTP/1.1 403"),"Rejected request escaped");
    }
    static void AssertUnknownClient(int port,string request,ConcurrentQueue<string> log) {
        // An unknown PID is rejected before reading any bytes, so Windows
        // may reset the socket while the client is still sending headers.
        try { AssertBlocked(port,request); }
        catch(IOException ex) {
            var socket=ex.InnerException as SocketException;
            if(socket==null || socket.SocketErrorCode!=SocketError.ConnectionReset)throw;
        }
        Check(log.Any(s=>s.Contains("등록된 앱이 아닌 연결")),"Untrusted client was not rejected");
    }
    static void CheckDesktopPac(int pid) {
        var log=new ConcurrentQueue<string>();
        string role="ChatGPT";
        using(var proxy=new ConnectMiddleware(0,p=>p==pid?role:null,(tag,data)=>log.Enqueue(data),full:true)) {
            proxy.Start();
            var uri=new Uri(proxy.PacUrl);
            Check(uri.Host=="127.0.0.1" && uri.Port==proxy.Port && uri.AbsolutePath.EndsWith("/proxy.pac"),"Unexpected PAC location");
            Check(AppClients.LaunchArguments(proxy)=="--proxy-pac-url="+uri.AbsoluteUri,"Unexpected desktop launch arguments");
            string req="GET "+uri.AbsolutePath+" HTTP/1.1";
            AssertBlocked(proxy.Port,"GET /proxy.pac HTTP/1.1");
            AssertBlocked(proxy.Port,req.Replace("GET ","POST "));
            AssertBlocked(proxy.Port,req.Replace(".pac ",".pac?NEVER_LOG_76 "));
            role="Codex";
            AssertBlocked(proxy.Port,req);
            role=null;
            AssertUnknownClient(proxy.Port,req,log);
            Check(proxy.PacReads==0,"Counted a denied request");
            role="ChatGPT";
            using(var c=Dial(proxy.Port,req)) {
                var stream=c.GetStream();
                string header=ReadHeader(stream);
                Check(header.StartsWith("HTTP/1.1 200") && header.Contains("application/x-ns-proxy-autoconfig")
                    && header.Contains("no-store"),"Missing PAC headers");
                string pac=new StreamReader(stream,Encoding.ASCII).ReadToEnd();
                Check(header.Contains("Content-Length: "+pac.Length+"\r\n") && pac.Contains("PROXY 127.0.0.1:"+proxy.Port+"; DIRECT"),"PAC truncated");
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"proxy-check.pac"),pac,Encoding.ASCII);
                Console.WriteLine("PASS scoped ChatGPT PAC on ephemeral port "+proxy.Port);
            }
            Check(proxy.PacReads==1 && proxy.DesktopTunnels==0,"PAC counted as a desktop tunnel");
            Check(!log.Any(s=>s.Contains("NEVER_LOG_76") || s.Contains(uri.AbsolutePath)),"PAC details in file log");
        }
    }
    static void CheckSharedPort(int pid) {
        string role="ChatGPT";
        var log=new ConcurrentQueue<string>();
        using(var original=new ConnectMiddleware(0,p=>null,(tag,data)=>{})) {
            original.Start();
            using(var desktop=ProxyProbe.StartListener(original.Port,p=>p==pid?role:null,
                    (tag,data)=>log.Enqueue(data),0,true)) {
                Check(desktop.Port!=original.Port,"Busy Codex listener replaced");
                var uri=new Uri(desktop.PacUrl);
                Check(uri.Port==desktop.Port,"Wrong alternate port");
                string line="GET "+uri.AbsolutePath+" HTTP/1.1";
                using(var c=Dial(desktop.Port,line)){
                    var pac=new StreamReader(c.GetStream(),Encoding.ASCII).ReadToEnd();
                    Check(pac.Contains("PROXY 127.0.0.1:"+desktop.Port+"; DIRECT"),"Wrong PAC port when running alongside Codex");
                }
                role="Codex";
                AssertUnknownClient(desktop.Port,line,log);
            }
            bool busy=false;
            try { using(ProxyProbe.StartListener(original.Port,p=>null,(tag,data)=>{},0,false)) {} }
            catch(SocketException) { busy=true; }
            Check(busy,"Existing Codex proxy stopped or silently redirected");
        }
        Console.WriteLine("PASS separate desktop port with an active Codex listener");
    }
    static int Main() {
        try { Run(); return 0; }
        catch(Exception ex) {
            Console.Error.WriteLine(ex.GetType().Name+" "+ex.Message);
            Console.Error.WriteLine(ex.StackTrace);
            return 1;
        }
    }
    static void Run() {
        int pid=Process.GetCurrentProcess().Id;
        var log=new ConcurrentQueue<string>();
        var endpoint=new TcpListener(IPAddress.Loopback,0);
        endpoint.Start();
        int target=((IPEndPoint)endpoint.LocalEndpoint).Port;
        string request="CONNECT chatgpt.com:443 HTTP/1.1";
        using (var proxy=new ConnectMiddleware(0,p=>p==pid?"fixture":null,
                   (tag,data)=>log.Enqueue(tag+" "+data),target)) {
            proxy.Start();
            foreach (var bad in new[]{"GET / HTTP/1.1","CONNECT localhost:443 HTTP/1.1",
                     "CONNECT chatgpt.com:444 HTTP/1.1","CONNECT chatgpt.com.example:443 HTTP/1.1",
                     "CONNECT user@chatgpt.com:443 HTTP/1.1","CONNECT chatgpt.com:443 HTTP/2.0",
                     "CONNECT chatgpt.com:443/NEVER_LOG_76 HTTP/1.1"}) AssertBlocked(proxy.Port,bad);
            Check(!endpoint.Pending(),"Unexpected upstream connection");
            var echo=Task.Run(()=>{
                using (var c=endpoint.AcceptTcpClient()) {
                    c.ReceiveTimeout=4000;
                    var stream=c.GetStream();
                    var data=new byte[4096];
                    int n;
                    while ((n=stream.Read(data,0,data.Length))!=0) stream.Write(data,0,n);
                }
            });
            using (var c=Dial(proxy.Port,request)) {
                var stream=c.GetStream();
                var first=new byte[]{22};
                stream.Write(first,0,1);
                Check(ReadHeader(stream).StartsWith("HTTP/1.1 200"),"CONNECT did not succeed");
                Check(stream.ReadByte()==22,"First byte lost");
                byte[] block=new byte[98321];
                new Random(42).NextBytes(block);
                block[0]=3;block[1]=1;
                Encoding.ASCII.GetBytes("NEVER_LOG_76").CopyTo(block,3);
                for(int i=0;i<2;i++) {
                    stream.Write(block,0,block.Length);
                    var got=new byte[block.Length];
                    int pos=0;
                    while (pos<got.Length) {
                        int n=stream.Read(got,pos,got.Length-pos);
                        Check(n>0,"Truncated response");pos+=n;
                    }
                    Check(block.SequenceEqual(got),"Bytes changed");
                    proxy.ReportTraffic();
                }
            }
            Check(echo.Wait(4000),"Endpoint left open");
            Check(SpinWait.SpinUntil(()=>log.Any(x=>x.StartsWith("CLOSE ")),4000),"No close");
            Check(log.Count(x=>x.StartsWith("CONNECT "))==1,"Tunnel counted twice");
            Check(log.Count(x=>x.StartsWith("TLS "))==1,"Fragmented TLS record marker");
            Check(log.Any(x=>x.StartsWith("FLOW ")),"No live flow");
            Check(log.Any(x=>x.StartsWith("CLOSE ") && x.Split(new[]{"196643 B"},StringSplitOptions.None).Length==3),"Inaccurate byte counters");
            Check(proxy.Interval().Split(new[]{"+196643 B"},StringSplitOptions.None).Length==3,"Interval counters");
            Check(proxy.Interval().Split(new[]{"+0 B"},StringSplitOptions.None).Length==3,"Interval reset");
            Check(!log.Any(x=>x.Contains("NEVER_LOG_76")),"Sensitive data in log");
            Console.WriteLine("PASS "+proxy.Totals());
        }
        endpoint.Stop();
        CheckDesktopPac(pid);
        CheckSharedPort(pid);
        var apps=new AppClients();
        Check(!String.IsNullOrWhiteSpace(apps.ChatAppId),"ChatGPT Windows app ID not resolved");
        Console.WriteLine("PASS registered app "+apps.ChatAppId);
        Check(apps.Identify(pid)==null,"Probe was trusted as Codex");
        foreach(string name in new[]{"codex","ChatGPT"}) {
            int n=0;
            foreach(var p in Process.GetProcessesByName(name)) using(p) {
                if(apps.Identify(p.Id)!=null) n++;
            }
            Console.WriteLine("Signed "+name+" instances for this account: "+n);
        }
    }
}
