// Loopback HTTP CONNECT proxy. Only the explicit body viewer supplies a local inspection port.
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Coroxy.Probe {
  sealed class ConnectMiddleware : IDisposable {
    readonly TcpListener listener;
    readonly Func<int,string> identify;
    readonly Action<string,string> log;
    readonly ConcurrentDictionary<int,Tunnel> active = new ConcurrentDictionary<int,Tunnel>();
    readonly SemaphoreSlim slots = new SemaphoreSlim(64);
    readonly int fixture, viewer;
    readonly string[] inspectHosts;
    readonly string pacPath;
    int pacReads, desktopTunnels;
    public int PacReads { get {return Volatile.Read(ref pacReads);} }
    public int DesktopTunnels { get {return Volatile.Read(ref desktopTunnels);} }
    public string PacUrl {
        get {
            if(pacPath==null || Port==0)throw new InvalidOperationException();
            return "http://127.0.0.1:"+Port+pacPath;
        }
    }
    volatile bool stopping;
    int nextId, connected, tlsPairs, denied, failed;
    long sent, received;
    long lastSent, lastReceived;
    public int Port { get; private set; }

    public ConnectMiddleware(int port, Func<int,string> identify, Action<string,string> log, int fixture=0, int viewer=0, bool full=false) {
        if (fixture!=0 && port!=0) throw new ArgumentException("Test port must be ephemeral");
        if (viewer!=0 && (fixture!=0 || viewer==port || viewer<1024 || viewer>65535))
            throw new ArgumentException("Invalid inspection port");
        this.identify=identify;
        this.log=log;
        this.fixture=fixture;
        this.viewer=viewer;
        inspectHosts=InspectionHosts(full);
        if(full)pacPath="/"+Guid.NewGuid().ToString("N")+"/proxy.pac";
        listener = new TcpListener(IPAddress.Loopback,port);
        listener.ExclusiveAddressUse=true;
    }
    public void Start() {
        listener.Start(64);
        Port=((IPEndPoint)listener.LocalEndpoint).Port;
        new Thread(Accept) {IsBackground=true}.Start();
    }

    [DllImport("iphlpapi.dll")]
    static extern int GetExtendedTcpTable([Out] byte[] buffer, ref int size, bool sorted,
                                         int family, int tableClass, int reserved);

    // TCP_TABLE_OWNER_PID_ALL, IPv4. Check both loopback endpoints of the established socket.
    static int Owner(int clientPort,int listenerPort) {
        int size = 0;
        byte[] table = null;
        for (int i=0; i<4; i++) {
            int rc=GetExtendedTcpTable(table,ref size,false,2,5,0);
            if (rc==0 && table!=null) {
                int count=BitConverter.ToInt32(table,0);
                if (count<0 || count>(table.Length-4)/24) return 0;
                for (int n=0; n<count; n++) {
                    int p=4+n*24;
                    if (BitConverter.ToInt32(table,p)==5 &&
                        BitConverter.ToInt32(table,p+4)==0x0100007f &&
                        BitConverter.ToInt32(table,p+12)==0x0100007f &&
                        table[p+8]*256+table[p+9]==clientPort &&
                        table[p+16]*256+table[p+17]==listenerPort)
                        return BitConverter.ToInt32(table,p+20);
                }
                return 0;
            }
            if (rc!=122 || size<4 || size>32*1024*1024) return 0;
            table=new byte[size];
        }
        return 0;
    }

    // Read only as far as CRLF CRLF. A TLS ClientHello can be in the same TCP segment.
    static string ReadLineAndSkipHeaders(NetworkStream s) {
        var first=new StringBuilder();
        var clock=Stopwatch.StartNew();
        bool complete=false;
        uint tail=0;
        s.ReadTimeout=5000;
        for (int i=0; i<8192; i++) {
            int b=s.ReadByte();
            if (b<=0 || clock.ElapsedMilliseconds>5000) return null;
            if ((tail&255)==13 && b!=10 || b==10 && (tail&255)!=13) return null;
            tail=(tail<<8)|(byte)b;
            if (!complete) {
                if (b==10) complete=true;
                else if (b!=13) {
                    if (b<32 || b>126 || first.Length>=256) return null;
                    first.Append((char)b);
                }
            }
            if (tail==0x0d0a0d0a) return first.ToString();
        }
        return null;
    }

    internal static string[] InspectionHosts(bool full) {
        var names=new System.Collections.Generic.List<string> {
            "chatgpt.com","www.chatgpt.com","chat.openai.com","api.openai.com"
        };
        if(full) names.AddRange(new[]{"ws.chatgpt.com","desktop.chatgpt.com",
                                      "desktop.chat.openai.com","ab.chatgpt.com"});
        return names.ToArray();
    }
    static readonly string[] Hosts = new System.Collections.Generic.List<string>(InspectionHosts(true)) {
        "auth.openai.com","cdn.oaistatic.com"
    }.ToArray();

    // G scopes the browser proxy to chat destinations. Login, static assets
    // and other dependencies use their normal direct connections. No global
    // proxy variables are injected into the desktop's tools or helper processes.
    string PacScript() {
        var rules=new System.Collections.Generic.List<string>();
        foreach(string h in inspectHosts)
            if(h!="ab.chatgpt.com")rules.Add("host === '"+h+"'");
        return "function FindProxyForURL(url, host) {\n"+
            "  host = host.toLowerCase();\n"+
            @"  if (/^(?:https|wss):\/\/[^\/:?#]+(?::443)?(?:[\/?#]|$)/i.test(url) && ("+
            String.Join(" || ",rules)+")) return 'PROXY 127.0.0.1:"+Port+"; DIRECT';\n"+
            "  return 'DIRECT';\n}\n";
    }
    bool ServePac(NetworkStream client,string role,string line) {
        if(pacPath==null || role!="ChatGPT" ||
           (line!="GET "+pacPath+" HTTP/1.1" && line!="GET "+pacPath+" HTTP/1.0"))return false;
        string script=PacScript();
        Write(client,"HTTP/1.1 200 OK\r\nContent-Type: application/x-ns-proxy-autoconfig\r\n"+
            "Cache-Control: no-store\r\nConnection: close\r\nContent-Length: "+
            Encoding.ASCII.GetByteCount(script)+"\r\n\r\n"+script);
        Interlocked.Increment(ref pacReads);
        return true;
    }
    static string Target(string line) {
        if (line==null) return null;
        string[] part=line.Split(' ');
        if (part.Length!=3 || part[0]!="CONNECT" ||
            (part[2]!="HTTP/1.1" && part[2]!="HTTP/1.0")) return null;
        foreach (string h in Hosts)
            if (String.Equals(h+":443",part[1],StringComparison.OrdinalIgnoreCase)) return h;
        return null;
    }
    static void Write(NetworkStream s,string text) {
        byte[] data=Encoding.ASCII.GetBytes(text);
        s.Write(data,0,data.Length);
    }
    void Deny(NetworkStream s,string reason) {
        int n=Interlocked.Increment(ref denied);
        if (n<=10 || n%100==0) log("DENY",reason+" | 누적 "+n+"건");
        Write(s,"HTTP/1.1 403 Forbidden\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
    }

    sealed class Tunnel {
        public string name;
        public TcpClient down,up;
        public Stopwatch clock=Stopwatch.StartNew();
        public long tx,rx;
        public int tls;
        long lastTx,lastRx;
        public string Counters(bool changesOnly) {
            long a=Interlocked.Read(ref tx), b=Interlocked.Read(ref rx);
            if (changesOnly && a==lastTx && b==lastRx) return null;
            lastTx=a; lastRx=b;
            return name+" | 송신 "+a+" B | 수신 "+b+" B | "+clock.ElapsedMilliseconds+" ms";
        }
    }
    async Task Pump(Tunnel t,NetworkStream from,NetworkStream to,bool outgoing) {
        var buf=new byte[32768];
        int offset=0;
        bool looksLikeTls=true;
        while (true) {
            int n=await from.ReadAsync(buf,0,buf.Length);
            if (n==0) return;
            await to.WriteAsync(buf,0,n);
            if (outgoing) {
                Interlocked.Add(ref t.tx,n);
                Interlocked.Add(ref sent,n);
            } else {
                Interlocked.Add(ref t.rx,n);
                Interlocked.Add(ref received,n);
            }
            // Keep a boolean for the initial TLS handshake record in each direction.
            for (int j=0; j<n && offset<3; j++) {
                looksLikeTls &= offset==0 ? buf[j]==22 : offset==1 ? buf[j]==3 : buf[j]<=4;
                if (++offset==3 && looksLikeTls && Interlocked.Increment(ref t.tls)==2) {
                    Interlocked.Increment(ref tlsPairs);
                    log("TLS",t.name+" | 양방향 TLS 레코드 확인");
                }
            }
        }
    }

    async Task Serve(TcpClient client) {
        int id=Interlocked.Increment(ref nextId);
        Tunnel t=null;
        string name="#"+id;
        using (client)
        using (var remote=new TcpClient()) {
            try {
                client.NoDelay=remote.NoDelay=true;
                var down=client.GetStream();
                var peer=(IPEndPoint)client.Client.RemoteEndPoint;
                int pid=Owner(peer.Port,Port);
                string role=pid>0 && peer.Address.Equals(IPAddress.Loopback) ? identify(pid) : null;
                if (role==null) { Deny(down,"등록된 앱이 아닌 연결"); return; }
                string line=ReadLineAndSkipHeaders(down);
                if(ServePac(down,role,line))return;
                string host=Target(line);
                if (host==null) { Deny(down,role+" | 허용 범위 밖의 요청"); return; }
                name+=" "+role+" → "+host+":443";
                bool inspect=viewer!=0 && Array.IndexOf(inspectHosts,host)>=0;
                int local=inspect ? viewer : fixture;
                Task dial=local==0 ? remote.ConnectAsync(host,443) : remote.ConnectAsync(IPAddress.Loopback,local);
                if (await Task.WhenAny(dial,Task.Delay(10000))!=dial) throw new TimeoutException();
                await dial;
                var up=remote.GetStream();
                if (inspect) {
                    // Construct a new CONNECT from the allowlisted name. Never forward client headers.
                    Write(up,"CONNECT "+host+":443 HTTP/1.1\r\nHost: "+host+":443\r\n\r\n");
                    string status=ReadLineAndSkipHeaders(up);
                    if (status==null || !status.StartsWith("HTTP/1.1 200 ",StringComparison.Ordinal))
                        throw new IOException();
                    name+=" [검사]";
                }
                if (stopping) return;
                Write(down,"HTTP/1.1 200 Connection Established\r\n\r\n");
                t=new Tunnel {name=name,down=client,up=remote};
                active.TryAdd(id,t);
                Interlocked.Increment(ref connected);
                if(role=="ChatGPT" && inspect)Interlocked.Increment(ref desktopTunnels);
                log("CONNECT",name+" | 터널 연결");
                Task tx=Pump(t,down,up,true), rx=Pump(t,up,down,false);
                var first=await Task.WhenAny(tx,rx);
                if (!first.IsFaulted && !stopping) {
                    // Allow the opposite direction to drain after a half close.
                    (first==tx ? remote : client).Client.Shutdown(SocketShutdown.Send);
                    await Task.WhenAny(first==tx ? rx : tx,Task.Delay(2000));
                }
                client.Close();
                remote.Close();
                try { await Task.WhenAll(tx,rx); } catch (IOException) { }
            } catch (Exception ex) {
                if (!stopping && t==null) {
                    Interlocked.Increment(ref failed);
                    var se=ex as SocketException;
                    log("ERROR",name+" | "+(se!=null ? se.SocketErrorCode.ToString() : ex.GetType().Name));
                    try { Write(client.GetStream(),"HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n"); } catch { }
                }
            } finally {
                Tunnel entry;
                if (active.TryRemove(id,out entry)) log("CLOSE",entry.Counters(false));
                slots.Release();
            }
        }
    }
    void Accept() {
        while (!stopping) {
            try {
                var client=listener.AcceptTcpClient();
                if (!slots.Wait(0)) { Interlocked.Increment(ref denied); client.Close(); }
                else Task.Run(()=>Serve(client));
            } catch (Exception) {
                if (!stopping) { log("ERROR","연결 수락 실패"); Thread.Sleep(250); }
            }
        }
    }
    public void ReportTraffic() {
        foreach (var p in active) {
            var text=p.Value.Counters(true);
            if (text!=null) log("FLOW",text);
        }
    }
    public string Totals() {
        return "연결 "+connected+" | 유지 "+active.Count+" | 양방향 TLS "+tlsPairs+
            " | 거부 "+denied+" | 오류 "+failed+" | 송신 "+Interlocked.Read(ref sent)+
            " B | 수신 "+Interlocked.Read(ref received)+" B";
    }
    public string Interval() {
        long tx=Interlocked.Read(ref sent), rx=Interlocked.Read(ref received);
        string delta="송신 +"+(tx-lastSent)+" B | 수신 +"+(rx-lastReceived)+" B | 유지 "+active.Count;
        lastSent=tx;
        lastReceived=rx;
        return delta;
    }
    public void Dispose() {
        stopping=true;
        listener.Stop();
        foreach (var t in active.Values) { t.down.Close(); t.up.Close(); }
    }
  }
}
