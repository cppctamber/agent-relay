using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
namespace AgentRelay {
 internal static class Tests {
    static int total;
    static void Check(bool ok,string description){if(!ok)throw new Exception("FAIL "+description);total++;}
    static void Denied(Action a,string reason){
        try{a();}catch(ArgumentException){total++;return;}throw new Exception("Expected denial "+reason);
    }
    static Relay relay; static long clock;
    static string Call(string cmd,string actor,params string[] args){
        var req=new Dictionary<string,string>{{"cmd",cmd},{"as",actor}};
        for(int i=0;i<args.Length;i+=2)req.Add(args[i],args[i+1]);
        return relay.Handle(req,clock);
    }
    static Ticket Ask(string name,string resource){
        return Json.Read<Ticket>(Call("request",name,"resource",resource,"purpose","test","seconds","60"));
    }
    public static void Run(){
        string root=Path.Combine(Path.GetTempPath(),"relay-check-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{
            clock=Relay.Time();
            var testTime=DateTimeOffset.Parse("2023-12-26T00:00:00Z");
            var rows=Meter.Parse("Weekly (7 day) 32 % Resets Mon, 1 Jan 2024 at 4:00 pm Fable limit 7 % Resets Mon, 1 Jan 2024 at 4:00 pm",testTime);
            Check(rows.Count==2&&Json.Of(rows).Contains("68")&&Json.Of(rows).Contains("93"),"sidebar quotas");
            Check(!Meter.Parse("55% context used, click to compact",testTime).Any(),"context is not account usage");
            var history=Recovery.Classify(new List<Mark>{new Mark(clock-7200000,12),new Mark(clock-7200000+1000,41),new Mark(clock-7200000+20000,6008),
                new Mark(clock-60000,1074),new Mark(clock-59000,13),new Mark(clock,12)});
            Check(history[0].Kind=="orderly"&&history[1].Kind=="unexpected","separate boot windows");
            Check(Recovery.Classify(new List<Mark>{new Mark(clock,12)})[0].Kind=="unknown","absence is not evidence");
            const string restricted="claude-example-guest";
            var config=new Settings{GpuProviders=new[]{"claude"},Restricted=new[]{restricted},GpuLock=Path.Combine(root,"dummy.lock"),ProjectMail=root};
            const string a="claude-test1",b="claude-test2",c="codex-test";
            File.WriteAllText(Path.Combine(root,"COORDINATOR.md"),"Coordinator: **Claude Test1**\nCodex lead: **Codex Test**");
            string id;
            string fakeKey=Path.Combine(root,"state","operator.key");
            using(relay=new Relay(root,config,history,clock)){
                Call("set",a,"now","Models","touch","Workspace","next","Schema","plan","Server","checkpoint","check 2");
                Call("set",b,"now","Source","touch","workspace/api","next","Tape","plan","server/db");
                Call("set",c,"now","Review","touch","Workspace2");
                Denied(()=>Call("report",c,"for",a,"now","wrong"),"preserve first-party status");
                Call("report",a,"for","claude-new","now","prep");
                Denied(()=>Ask("claude-new","build"),"a lead report cannot claim a resource");
                Call("set","claude-new","now","prep");
                Call("done","claude-new");
                string board=Call("status",a);
                Check(board.Contains("\"kind\":\"planned\"")&&board.Contains("\"kind\":\"active\""),"conflicts");
                Check(!board.Contains("\"second\":\"codex-test\""),"no false prefix match");
                Call("set",a,"now","Schema");var one=Json.Read<Agent>(Call("heartbeat",a));
                Check(one.Was=="Models"&&one.Now=="Schema"&&one.Touch=="Server"&&one.Next=="","promote plan");
                Denied(()=>Ask(c,"gpu"),"codex gpu");
                File.WriteAllText(config.GpuLock,"other");
                Check(relay.CanStop(),"can stop empty host");
                var first=Ask(a,"gpu");var second=Ask(b,"gpu");
                Check(!relay.CanStop(),"protect active queue from shutdown");
                Check(first.Phase=="waiting"&&second.Phase=="waiting"&&File.ReadAllText(config.GpuLock)=="other","respect legacy");
                File.Delete(config.GpuLock);relay.Tick(clock);
                Check(File.ReadAllText(config.GpuLock).Contains(first.Id),"exclusive create");
                Denied(()=>Call("release",b,"ticket",first.Id,"confirmed","stopped"),"wrong holder");
                Call("release",a,"ticket",first.Id,"confirmed","stopped");
                var last=Ask(a,"gpu");
                Check(!File.Exists(config.GpuLock),"handover gap");
                clock+=2100;relay.Tick(clock);
                Check(File.ReadAllText(config.GpuLock).Contains(second.Id),"FIFO before reentrant");
                Call("cancel",a,"ticket",last.Id);
                clock+=31000;relay.Tick(clock);
                Check(Call("locks",b).Contains("blocked")&&File.Exists(config.GpuLock),"GPU worker safety");
                Call("release",b,"ticket",second.Id,"confirmed","stopped");
                Denied(()=>Call("request",b,"resource","gpu","purpose","soak","seconds","600"),"long turn requires authorization");
                Denied(()=>Call("approve",a,"for",b,"purpose","soak","seconds","600"),"typed name insufficient");
                string pass=File.ReadAllText(fakeKey);
                Denied(()=>Call("approve",a,"for",c,"purpose","soak","seconds","600","authorization",pass),"long approval cannot override provider policy");
                Check(Call("observe",c,"for",restricted,"state","active").Contains("active"),"lead observes guest");
                Denied(()=>Call("observe",b,"for",restricted,"state","active"),"no nonlead presence reports");
                Call("register",restricted,"now","private-test-label","session","private-token");
                var limited=Call("status",a);
                Check(limited.Contains(restricted)&&!limited.Contains("private-test-label")&&!limited.Contains("private-token"),"presence only");
                Denied(()=>Call("set",restricted,"now","private-test-label"),"no guest status");
                Denied(()=>Call("report",a,"for",restricted,"now","task"),"no guest assignment");
                Denied(()=>Ask(restricted,"gpu"),"no guest lock");
                Denied(()=>Call("send",restricted,"to",b,"subject","out","body","no"),"no outbound");
                Denied(()=>Call("send",c,"to",restricted,"subject","in","body","no","authorization",pass),"no codex contact even with key");
                Denied(()=>Call("send",b,"to",restricted,"subject","in","body","no","authorization",pass),"non-lead denied");
                Denied(()=>Call("send",a,"to",restricted,"subject","in","body","no"),"must authenticate");
                Call("send",a,"to",restricted,"subject","in","body","allowed inbound","authorization",pass);
                Check(Call("inbox",restricted).Contains("allowed inbound")&&!Call("events",a).Contains("allowed inbound"),"private inbound");
                var grant=Json.Read<Ticket>(Call("approve",a,"for",b,"purpose","soak","seconds","600","authorization",pass));
                clock+=2500;
                var soak=Json.Read<Ticket>(Call("request",b,"resource","gpu","purpose","soak","seconds","600","approval",grant.Id));
                Check(soak.Phase=="granted"&&soak.Deadline==clock+600000&&soak.Expires==clock+30000,"long turn still expires without heartbeat");
                Call("release",b,"ticket",soak.Id,"confirmed","stopped");
                Denied(()=>Call("request",b,"resource","gpu","purpose","soak","seconds","600","approval",grant.Id),"approval consumed");
                var t=Ask(a,"build");var v=Ask(b,"build");clock+=20000;
                Call("renew",b,"ticket",v.Id);clock+=11000;relay.Tick(clock);
                Check(!Call("locks",a).Contains(t.Id),"lapsed non-GPU lease");
                clock+=2200;relay.Tick(clock);
                Check(Json.Read<Ticket>(Call("renew",b,"ticket",v.Id)).Phase=="granted","waiter promoted");
                var msg=Call("send",a,"to",b,"subject","sample","body","sample body","request-id","1");
                Check(msg==Call("send",a,"to",b,"subject","sample","body","sample body","request-id","1"),"retry");
                id=Json.Read<Message>(msg).Id;
                Check(Directory.GetFiles(Path.Combine(root,"state","mail",b)).Length==1,"one mail export");
                Denied(()=>Call("read",c,"id",id),"wrong recipient");
                Call("done",c);
            }
            using(relay=new Relay(root,config,history,clock+2000)){
                string interrupted=Call("recovery",a);
                Check(interrupted.Contains("Schema")&&!interrupted.Contains("\"Name\":\"codex-test\""),"interrupted checkpoint");
                Check(Call("messages",b).Contains("sample body"),"durable inbox");
                Check(Json.Read<Message>(Call("read",b,"id",id)).ReadAt.HasValue,"explicit read");
                Check(Json.Read<Message>(Call("reply",b,"id",id,"body","reply")).Thread==id,"reply");
                Check(Call("events",a).Contains("mail.read"),"cursor replay");
                Check(!Call("events",a,"after","999999").Contains("mail.read"),"cursor lower bound");
            }
            Console.WriteLine(total+" scratch checks passed");
        }finally{
            if(Path.GetDirectoryName(root).TrimEnd('\\')==Path.GetTempPath().TrimEnd('\\')&&Path.GetFileName(root).StartsWith("relay-check-"))Directory.Delete(root,true);
        }
    }
 }
}
