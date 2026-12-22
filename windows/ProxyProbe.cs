using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace Coroxy.Probe {
  // Resolve both signed executables once, before opening the test port. Recheck
  // the process image and token per connection so an app restart is supported.
  sealed class AppClients {
    readonly string desktop, cli;
    internal readonly string ChatAppId;
    readonly SecurityIdentifier account;
    [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    class ActivationManager {}
    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivationManager {
        void ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appId,
            [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint processId);
    }
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref int length);

    public AppClients() {
        using (var me=WindowsIdentity.GetCurrent()) account=me.User;
        const string discover =
            "$ErrorActionPreference='Stop';"+
            "$pkg=Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1;"+
            "if(!$pkg){exit 1};"+
            @"foreach($file in 'app\ChatGPT.exe','app\resources\codex.exe'){"+
            "$path=Join-Path $pkg.InstallLocation $file;"+
            "if((Get-AuthenticodeSignature -LiteralPath $path).Status -ne 'Valid'){exit 2}};"+
            "$appId='';try{"+
            "$manifest=Get-AppxPackageManifest -Package $pkg.PackageFullName;"+
            @"$entry=$manifest.Package.Applications.Application|Where-Object {$_.Id -eq 'App' -and $_.Executable.Replace('/','\') -eq 'app\ChatGPT.exe'};"+
            "if($entry){$appId=$pkg.PackageFamilyName+'!App'}}catch{};"+
            "[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($pkg.InstallLocation))+'|'+$appId";
        var info=new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoProfile -NonInteractive -Command \""+discover+"\"") {
            UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true,
            RedirectStandardError=true
        };
        // A PowerShell 7 parent may otherwise inject its incompatible security module into 5.1.
        info.EnvironmentVariables["PSModulePath"]=Path.Combine(Path.GetDirectoryName(info.FileName),"Modules");
        using (var p=Process.Start(info)) {
            var output=p.StandardOutput.ReadToEndAsync();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(30000)) { p.Kill(); throw new TimeoutException(); }
            if (p.ExitCode!=0) throw new InvalidOperationException();
            string[] parts=output.Result.Trim().Split('|');
            string root=Encoding.UTF8.GetString(Convert.FromBase64String(parts[0]));
            if (!Path.IsPathRooted(root)) throw new InvalidOperationException();
            if(parts.Length==2 && parts[1].StartsWith("OpenAI.Codex_",StringComparison.OrdinalIgnoreCase) &&
               parts[1].EndsWith("!App",StringComparison.Ordinal)) ChatAppId=parts[1];
            desktop=Path.Combine(root,@"app\ChatGPT.exe");
            cli=Path.Combine(root,@"app\resources\codex.exe");
        }
    }
    public string Identify(int pid) {
        IntPtr proc=OpenProcess(0x1000,false,pid);
        if (proc==IntPtr.Zero) return null;
        try {
            int len=32768;
            var path=new StringBuilder(len);
            if (!QueryFullProcessImageName(proc,0,path,ref len)) return null;
            string file=path.ToString();
            string role=String.Equals(file,cli,StringComparison.OrdinalIgnoreCase) ? "Codex" :
                String.Equals(file,desktop,StringComparison.OrdinalIgnoreCase) ? "ChatGPT" : null;
            IntPtr token;
            if (role==null || !OpenProcessToken(proc,8,out token)) return null;
            try {
                using (var identity=new WindowsIdentity(token)) return account.Equals(identity.User) ? role : null;
            } finally { CloseHandle(token); }
        } catch { return null; }
        finally { CloseHandle(proc); }
    }
    internal static string LaunchArguments(ConnectMiddleware proxy) {
        return "--proxy-pac-url="+proxy.PacUrl;
    }
    internal static bool IsChatGPTRunning() {
        var running=Process.GetProcessesByName("ChatGPT");
        foreach(var p in running)p.Dispose();
        return running.Length!=0;
    }
    public string LaunchChatGPT(ConnectMiddleware proxy) {
        // Activate the registered app with its usual Windows package identity.
        // Starting ChatGPT.exe directly can select a different data directory.
        if(IsChatGPTRunning())return "ChatGPT가 실행 중입니다. 작업을 마치고 트레이에서도 종료한 뒤 G를 누르세요.";
        if(ChatAppId==null)return "ChatGPT의 Windows 앱 등록을 확인하지 못했습니다. 시작 메뉴에서 설치 상태를 확인하세요.";
        var manager=(IActivationManager)new ActivationManager();
        try {
            uint pid;
            manager.ActivateApplication(ChatAppId,LaunchArguments(proxy),2,out pid);
            if(pid==0)return "ChatGPT 실행을 확인하지 못했습니다.";
            return null;
        } finally {Marshal.ReleaseComObject(manager);}
    }
  }

  static class ProxyProbe {
    const int Port=18767;
    const string Proxy="http://127.0.0.1:18767";
    static readonly ManualResetEvent Stop=new ManualResetEvent(false);
    static readonly object Output=new object();
    static StreamWriter file;
    static bool logFailed;
    static void Log(string tag,string msg) {
        lock(Output) {
            string line=DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz")+" ["+tag+"] "+msg;
            if (!Console.IsOutputRedirected) {
                Console.ForegroundColor=tag=="ERROR" ? ConsoleColor.Red : tag=="DENY" ? ConsoleColor.Yellow :
                    tag=="TLS" || tag=="READY" ? ConsoleColor.Green : tag=="MARK" || tag=="CONNECT" ?
                    ConsoleColor.Cyan : ConsoleColor.Gray;
            }
            Console.WriteLine(line);
            if (!Console.IsOutputRedirected) Console.ResetColor();
            if (file==null || logFailed) return;
            try { file.WriteLine(line); }
            catch(IOException) {
                logFailed=true;
                Console.WriteLine("로그를 기록할 수 없습니다. 콘솔에서 상태를 확인하세요.");
            }
        }
    }
    static void OpenLog() {
        string dir=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"logs");
        Directory.CreateDirectory(dir);
        if ((File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0) throw new IOException();
        string path=Path.Combine(dir,"connect-"+DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+".log");
        file=new StreamWriter(new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read),
            new UTF8Encoding(false)) { AutoFlush=true };
        Console.WriteLine("로그 파일  "+path);
    }
    // Only the interactive console is a permitted sink. A redirected stream
    // (including PowerShell tee or a pipeline) must not receive any body data.
    static void BodyLine(string text) {
        if(Console.IsOutputRedirected)return;
        lock(Output) {
            Console.ForegroundColor=ConsoleColor.White;
            Console.WriteLine(DateTimeOffset.Now.ToString("HH:mm:ss.fff")+" "+text);
            Console.ResetColor();
        }
    }
    internal static ConnectMiddleware StartListener(int port,Func<int,string> identify,Action<string,string> log,
                                                     int viewer,bool full) {
        var proxy=new ConnectMiddleware(port,identify,log,viewer:viewer,full:full);
        try {
            proxy.Start();
            return proxy;
        } catch(SocketException ex) {
            proxy.Dispose();
            if(!full || (ex.SocketErrorCode!=SocketError.AddressAlreadyInUse &&
                         ex.SocketErrorCode!=SocketError.AccessDenied))throw;
        }
        // A running Codex proxy can keep its .env port. The desktop reads its
        // own port from the PAC and does not need to inherit an environment.
        var desktop=new ConnectMiddleware(0,p=>identify(p)=="ChatGPT"?"ChatGPT":null,log,
                                          viewer:viewer,full:true);
        try { desktop.Start(); return desktop; }
        catch { desktop.Dispose(); throw; }
    }
    static void Run(AppClients apps,BodyRelay viewer) {
        using (var proxy=StartListener(Port,apps.Identify,Log,viewer==null?0:viewer.Port,
                                      viewer!=null && viewer.Full)) {
            bool chatOnly=proxy.Port!=Port;
            string address="http://127.0.0.1:"+proxy.Port;
            Log("READY",address+(chatOnly?" | ChatGPT | ":" | Codex · ChatGPT | ")+
                (viewer==null?"HTTP CONNECT | TLS 복호화 없음":"mitmproxy | 대화 본문 콘솔 전용"));
            Console.WriteLine();
            if(chatOnly) {
                BodyLine("18767 포트를 사용할 수 없어 이 창은 일반 ChatGPT 전용으로 실행됩니다.");
                BodyLine("기존 Codex 프록시와 .env는 그대로 두세요. 이 창에서 G를 누르면 임시 포트가 적용됩니다.");
            } else {
                Console.WriteLine(@"Codex 전용  %USERPROFILE%\.codex\.env 시험 설정");
                Console.WriteLine("HTTP_PROXY="+Proxy);
                Console.WriteLine("HTTPS_PROXY="+Proxy);
                Console.WriteLine("NO_PROXY=localhost,127.0.0.1,::1");
                Console.WriteLine("기존 .env는 백업하세요. 종료 전에는 시험 설정을 원래대로 되돌리고 앱을 다시 시작하세요.");
            }
            Console.WriteLine("Enter  구간 전송량    S  누적 합계    Ctrl+C  콘솔 종료");
            Console.WriteLine();
            if(viewer!=null) {
                BodyLine("REQ = 요청, RES = 응답 | B = 본문 표시 켜기/끄기 | 본문은 콘솔 전용입니다.");
                BodyLine("logs 폴더에 연결 통계와 Codex 이벤트(events-wire-*.jsonl)를 따로 기록합니다.");
                if(viewer.Full) {
                    BodyLine("세션 전체 보기 | 같은 BODY 번호로 요청과 응답을 연결합니다. 긴 본문은 [순서/전체]로 표시합니다.");
                    BodyLine("G = ChatGPT 실행 (대화 서버만 프록시 사용, 연결 실패 시 직접 연결 가능)");
                    BodyLine("인증 경로, 헤더, 쿼리와 바이너리는 제외합니다. 알려진 인증값과 비공개 지시문은 가립니다.");
                }
                BodyLine("대화가 화면에 보입니다. 화면 공유와 터미널 기록에 주의하세요.");
            }
            Log("WAIT","연결 대기 중 | 한 터널에 여러 요청이 올 수 있습니다.");
            var clock=Stopwatch.StartNew();
            long nextFlow=1000, nextStatus=30000;
            int mark=0;
            long launchCheck=0;
            int pacBefore=0, tunnelsBefore=0;
            bool pacConfirmed=false;
            while (!Stop.WaitOne(viewer==null?125:30)) {
                if(viewer!=null) {
                    if(!viewer.Alive)throw new IOException("viewer-exited");
                    viewer.Display(BodyLine);
                }
                if(launchCheck!=0) {
                    if(!pacConfirmed && proxy.PacReads>pacBefore) {
                        pacConfirmed=true;
                        BodyLine("ChatGPT가 대화 서버용 프록시 설정을 읽었습니다.");
                    }
                    if(pacConfirmed && proxy.DesktopTunnels>tunnelsBefore) {
                        BodyLine("ChatGPT 프록시 연결 확인. 전송한 대화의 REQ와 RES를 확인하세요.");
                        launchCheck=0;
                    } else if(clock.ElapsedMilliseconds>=launchCheck) {
                        BodyLine(pacConfirmed?"설정은 전달됐지만 ChatGPT 연결이 아직 없습니다. 대화를 열어 확인하세요.":
                            "ChatGPT가 프록시 설정을 읽었는지 확인되지 않았습니다. 직접 연결일 수 있습니다.");
                        launchCheck=0;
                    }
                }
                if (!Console.IsInputRedirected && Console.KeyAvailable) {
                    var key=Console.ReadKey(true).Key;
                    if (key==ConsoleKey.Enter) {
                        proxy.ReportTraffic();
                        Log("MARK","──────── 구간 "+(++mark)+" ──────── "+proxy.Interval());
                    } else if (key==ConsoleKey.S) Log("TOTAL",proxy.Totals());
                    else if (key==ConsoleKey.B && viewer!=null) {
                        viewer.Toggle();
                        BodyLine(viewer.Enabled?"본문 표시 켜짐":"본문 표시 꺼짐");
                    } else if (key==ConsoleKey.G && viewer!=null && viewer.Full) {
                        try {
                            int reads=proxy.PacReads, tunnels=proxy.DesktopTunnels;
                            string failure=apps.LaunchChatGPT(proxy);
                            if(failure!=null)BodyLine(failure);
                            else {
                                pacBefore=reads;
                                tunnelsBefore=tunnels;
                                pacConfirmed=false;
                                launchCheck=clock.ElapsedMilliseconds+30000;
                                BodyLine("Windows에 ChatGPT 실행을 요청했습니다. 대화 서버 연결을 확인 중입니다.");
                            }
                        } catch(Exception ex) {
                            BodyLine("ChatGPT를 실행하지 못했습니다. Windows 오류 0x"+ex.HResult.ToString("X8"));
                        }
                    }
                }
                if (clock.ElapsedMilliseconds>=nextFlow) {
                    proxy.ReportTraffic();
                    nextFlow=clock.ElapsedMilliseconds+1000;
                }
                if (clock.ElapsedMilliseconds>=nextStatus) {
                    Log("TOTAL",proxy.Totals());
                    nextStatus=clock.ElapsedMilliseconds+30000;
                }
            }
            Log("STOP",proxy.Totals());
        }
    }
    static int Main(string[] args) {
        Console.OutputEncoding=new UTF8Encoding(false);
        Console.CancelKeyPress+=(sender,e)=>{ e.Cancel=true; Stop.Set(); };
        bool body=args.Length==1 && args[0]=="--body";
        bool full=false;
        if(args.Length!=0 && !body) { Console.WriteLine("지원 옵션  --body"); return 2; }
#if FULL_BODY
        body=full=true;
#elif BODY_CONSOLE
        body=true;
#endif
        Console.WriteLine(full?"Coroxy  ·  ChatGPT 세션 전체 본문":body?"Coroxy  ·  요청과 응답 본문  2단계":"Coroxy  ·  프록시 연결 시험  1단계");
        if(body && Console.IsOutputRedirected) {
            Console.Error.WriteLine("본문 모드는 콘솔에서만 실행할 수 있습니다. 출력 리디렉션을 해제하세요.");
            return 2;
        }
        string step="로그 폴더를 열 수 없습니다.";
        try {
            OpenLog();
            step="Windows용 ChatGPT와 내장 Codex의 설치 경로 또는 서명을 확인할 수 없습니다.";
            Log("CHECK","현재 계정에 설치된 앱의 서명 확인 중");
            var apps=new AppClients();
            using(var viewer=body?new BodyRelay(full):null) {
                if(viewer!=null) {
                    step="본문 검사기를 시작하지 못했습니다. 기존 신뢰 CA, mitmdump 12.2.3과 "+(full?"body-full":"body")+" 폴더를 확인하세요.";
                    viewer.Start();
                }
                step="시험을 진행할 수 없습니다.";
                if (!Stop.WaitOne(0)) Run(apps,viewer);
            }
            return 0;
        } catch(SocketException e) {
            Log("ERROR",e.SocketErrorCode==SocketError.AddressAlreadyInUse ?
                "18767 포트가 이미 사용 중입니다. 먼저 열린 시험 콘솔을 확인하세요." :
                "시험 포트를 열 수 없습니다. "+e.SocketErrorCode);
        } catch(Exception ex) {
            Log("ERROR",step+" ("+ex.GetType().Name+")");
        } finally {
            lock(Output) {if (file!=null) {file.Dispose();file=null;}}
        }
        if (!Console.IsInputRedirected && !Console.IsOutputRedirected) {
            Console.WriteLine("Enter 키로 닫기");
            Console.ReadLine();
        }
        return 1;
    }
  }
}
