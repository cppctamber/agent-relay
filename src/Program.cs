using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Security.Principal;
using System.Security.AccessControl;

namespace AgentRelay {
 internal static class Program {
    static readonly string root=AppDomain.CurrentDomain.BaseDirectory;
    static readonly string folder=Path.Combine(root,"state");
    static readonly SecurityIdentifier sid=WindowsIdentity.GetCurrent().User;
    static string channel;
    static readonly Encoding wire=new UTF8Encoding(false,true);
    static string Channel(){
        using(var hash=System.Security.Cryptography.SHA256.Create()){
            string tag=BitConverter.ToString(hash.ComputeHash(wire.GetBytes(root.ToLowerInvariant()))).Replace("-","").Substring(0,12);
            return "AgentRelay.v1."+sid.Value+"."+tag;
        }
    }
    static void Log(string text){Relay.Log(folder,text);}
    static string ReadLine(PipeStream pipe,int timeout,int maximum){
        var b=new byte[8192];var timer=Stopwatch.StartNew();
        using(var output=new MemoryStream()){
            while(output.Length<=maximum){
                var ar=pipe.BeginRead(b,0,b.Length,null,null);
                int n;
                using(var wait=ar.AsyncWaitHandle){
                    if(!wait.WaitOne(Math.Max(1,timeout-(int)timer.ElapsedMilliseconds)))throw new TimeoutException("Pipe timeout");
                    n=pipe.EndRead(ar);
                }
                if(n==0)throw new EndOfStreamException();
                int pos=Array.IndexOf(b,(byte)10,0,n);output.Write(b,0,pos<0?n:pos);
                if(output.Length>maximum)throw new ArgumentException("Request too large");
                if(pos>=0)return wire.GetString(output.ToArray()).TrimEnd('\r');
            }
        }
        throw new ArgumentException("Request too large");
    }
    static void WriteLine(PipeStream pipe,string s){
        var bytes=wire.GetBytes(s+"\n");
        var ar=pipe.BeginWrite(bytes,0,bytes.Length,null,null);
        using(var wait=ar.AsyncWaitHandle){
            if(!wait.WaitOne(3000))throw new TimeoutException("Write timeout");
            pipe.EndWrite(ar);
        }
    }
    static NamedPipeServerStream Listener(){
        var acl=new PipeSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),PipeAccessRights.FullControl,AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(sid,PipeAccessRights.FullControl,AccessControlType.Allow));
        return new NamedPipeServerStream(channel,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous,8192,8192,acl);
    }
    static long due;
    static Process meter;
    static void Schedule(Settings config){
        if(config.RefreshMinutes<1||Relay.Time()<due)return;
        due=Relay.Time()+60000L*config.RefreshMinutes;
        if(meter!=null){
            if(!meter.HasExited){Log("Previous usage collector has not exited. Skipping.");return;}
            meter.Dispose();
        }
        try{
            meter=Process.Start(new ProcessStartInfo(Path.Combine(root,"RelayHost.exe"),"--collect"){WorkingDirectory=root,UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden});
        }catch(Exception e){Log("Usage collector unavailable "+e.GetType().Name);}
    }
    static void Serve(){
        Directory.CreateDirectory(folder);
        FileStream ownership;
        try{ownership=new FileStream(Path.Combine(folder,"host.guard"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
        catch(IOException){return;}
        using(ownership){
            var config=Json.Read<Settings>(File.ReadAllText(Path.Combine(root,"settings.json")));
            if(config==null||config.Restricted==null||String.IsNullOrWhiteSpace(config.OperatorName)||config.OperatorName.Contains("-")||config.RefreshMinutes<0||String.IsNullOrWhiteSpace(config.ProjectMail)||String.IsNullOrWhiteSpace(config.GpuLock)||config.GpuProviders==null||config.Leads==null||config.Roles==null||config.MaxSeconds<=0||config.MaxSeconds>3600||config.LongTurnSeconds<config.MaxSeconds||config.LongTurnSeconds>3600)
                throw new InvalidDataException("Check settings.json");
            using(var relay=new Relay(root,config,Recovery.Scan(),Relay.Time())){
                Log("Ready "+channel);bool run=true;
                while(run){
                    Schedule(config);
                    using(var server=Listener()){
                        var ar=server.BeginWaitForConnection(null,null);
                        using(var wait=ar.AsyncWaitHandle){
                            while(!wait.WaitOne(750)){relay.Tick(Relay.Time());Schedule(config);}
                            server.EndWaitForConnection(ar);
                        }
                        try{
                            string reply;
                            try{
                                var p=Json.Read<Dictionary<string,string>>(ReadLine(server,2000,64000));
                                if(p==null||p.Values.Any(v=>v==null||v.IndexOf('\0')>=0))throw new ArgumentException("Use string parameters");
                                if(p["cmd"]=="stop"){relay.Stop(p);run=false;reply="{\"stopping\":true}";}
                                else reply=relay.Handle(p,Relay.Time());
                                reply="{\"ok\":true,\"data\":"+reply+"}";
                            }catch(Exception ex){reply=Json.Of(new{ok=false,error=ex.Message});}
                            WriteLine(server,reply);
                        }catch(IOException){}catch(TimeoutException){}
                    }
                }
                Log("Stopped");
            }
        }
    }
    static string Request(Dictionary<string,string> p){
        using(var c=new NamedPipeClientStream(".",channel,PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Identification)){
            try{c.Connect(220);}
            catch(TimeoutException){
                if(p["cmd"]=="stop")throw new TimeoutException("No response from host. Verify its process before updating.");
                var info=new ProcessStartInfo(Path.Combine(root,"RelayHost.exe")){WorkingDirectory=root,UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden};
                using(var child=Process.Start(info)){}
                c.Connect(12000);
            }
            WriteLine(c,Json.Of(p));string response=ReadLine(c,12000,16000000);
            const string prefix="{\"ok\":true,\"data\":";
            if(!response.StartsWith(prefix,StringComparison.Ordinal))throw new ArgumentException(response);
            return response.Substring(prefix.Length,response.Length-prefix.Length-1);
        }
    }
    // Value-less switches. Every other key takes the next argument verbatim, even one that starts with --.
    static readonly string[] Switches={"unread","all"};
    internal static Dictionary<string,string> Parse(string[] args){
        int i=1;
        var cmd=args[0].ToLowerInvariant();
        if(cmd=="get"&&args.Length>1){cmd=args[1].TrimStart('/');i=2;}
        var p=new Dictionary<string,string>{{"cmd",cmd}};
        // role set <role> <agents> and role clear <role> take positional words.
        if(cmd=="role"){foreach(string field in new[]{"action","role","agents"})if(i<args.Length&&!args[i].StartsWith("--"))p[field]=args[i++];}
        else if(i<args.Length&&!args[i].StartsWith("--"))p["resource"]=args[i++];
        while(i<args.Length){
            string k=args[i++];if(!k.StartsWith("--"))throw new ArgumentException("Expected --key value");
            k=k.Substring(2);
            if(Switches.Contains(k)){p.Add(k,"true");continue;}
            if(i>=args.Length)throw new ArgumentException("Supply a value for --"+k);
            p.Add(k,args[i++]);
        }
        if(!p.ContainsKey("as")&&Environment.GetEnvironmentVariable("RELAY_AGENT")!=null)p["as"]=Environment.GetEnvironmentVariable("RELAY_AGENT");
        if(cmd!="mcp"&&!p.ContainsKey("token")&&Environment.GetEnvironmentVariable("RELAY_TOKEN")!=null)p["token"]=Environment.GetEnvironmentVariable("RELAY_TOKEN");
        if(cmd=="revoke"||cmd=="approve"||cmd=="send"||cmd=="supersede")p["authorization"]=Environment.GetEnvironmentVariable("RELAY_OPERATOR")??"";
        if(cmd=="send"||cmd=="reply"||cmd=="report"||cmd=="observe"||cmd=="stop"||cmd=="role"||cmd=="supersede")p["coordinator"]=Environment.GetEnvironmentVariable("RELAY_COORDINATOR")??"";
        return p;
    }
    public static int Main(string[] args){
        try{
            channel=Channel();
#if HOST
            if(args.Length==1&&args[0]=="--collect")Meter.Collect(root,Json.Read<Settings>(File.ReadAllText(Path.Combine(root,"settings.json"))));else Serve();
#else
            Console.OutputEncoding=wire;
            if(args.Length==0||args[0]=="help"){
                Console.WriteLine("Relay mcp | status | agents | roles | free | recovery | usage | get /usage/agents | goals | skills | events | watch | locks | ping | stop");
                Console.WriteLine("Relay role set <role> <agent>[,<agent>] | role clear <role>   (coordinator token and RELAY_COORDINATOR)");
                Console.WriteLine("Relay usage --agent name [--since hours] | candidates");
                Console.WriteLine("Relay inbox [--unread] [--since hours] [--all] | send ... [--expires hours] [--supersedes id] | supersede --id id");
                Console.WriteLine("Relay set --state free --context-loaded \"skill-a,area:x\"   |   send --to role:<name> --subject s --body b");
                Console.WriteLine("Relay set --as codex-name --now task --touch scope --next task --plan scope --checkpoint note");
                Console.WriteLine("Relay register | heartbeat | done | leave | inbox | send | read | reply | request | renew | cancel | release --as provider-name [--session id]");
                Console.WriteLine("register --session id prints a session token once. Later calls need --as and the token, from --token or RELAY_TOKEN. The token implies its session.");
                Console.WriteLine("See README.md for fields and limits. Local pipe: "+channel);return 0;
            }
            if(args[0]=="test"){Tests.Run();return 0;}
            if(!File.Exists(Path.Combine(root,"settings.json")))throw new ArgumentException("Run Initialize.ps1 in the application folder first.");
            if(args[0]=="mcp")return Mcp.Run(Parse(args),Request);
            var p=Parse(args);
            if(p["cmd"]=="watch"){
                p["cmd"]="events";
                if(!p.ContainsKey("after")){
                    var b=Json.Read<Dictionary<string,object>>(Request(new Dictionary<string,string>{{"cmd","status"}}));
                    p["after"]=b["cursor"].ToString();
                }
                while(true){
                    var r=Json.Read<Dictionary<string,object>>(Request(p));
                    foreach(var item in (System.Collections.IEnumerable)r["events"])Console.WriteLine(Json.Of(item));
                    p["after"]=r["cursor"].ToString();Thread.Sleep(1500);
                }
            }
            Console.WriteLine(Request(p));
#endif
            return 0;
        }catch(Exception ex){
#if HOST
            Log(ex.ToString());
#else
            Console.Error.WriteLine(ex.Message);
#endif
            return 1;
        }
    }
 }
}
