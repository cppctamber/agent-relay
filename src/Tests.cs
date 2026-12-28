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
    static string Refusal(Action a){
        try{a();}catch(ArgumentException e){total++;return e.Message;}throw new Exception("Expected a refusal");
    }
    static Dictionary<string,object>[] Box(string who,params string[] args){
        return ((System.Collections.IEnumerable)Json.Read<Dictionary<string,object>>(Call("inbox",who,args))["mail"]).Cast<Dictionary<string,object>>().ToArray();
    }
    const long Interval15=900000;
    static bool Refused(Action a){try{a();return false;}catch(ArgumentException){return true;}}
    static string Events(string actor,string after){return Call("events",actor,"after",after);}
    static Relay relay; static long clock;
    static readonly Dictionary<string,string> tokens=new Dictionary<string,string>(),sessions=new Dictionary<string,string>();
    // Raw sends exactly the supplied fields. Call adds the actor's session and token and keeps any token issued.
    static string Raw(string cmd,string actor,params string[] args){
        var req=new Dictionary<string,string>{{"cmd",cmd},{"as",actor}};
        for(int i=0;i<args.Length;i+=2)req[args[i]]=args[i+1];
        return relay.Handle(req,clock);
    }
    static string Call(string cmd,string actor,params string[] args){
        var req=new Dictionary<string,string>{{"cmd",cmd},{"as",actor}};
        string value;
        req["session"]=sessions.TryGetValue(actor,out value)?value:"s-"+actor;
        if(tokens.TryGetValue(actor,out value))req["token"]=value;
        for(int i=0;i<args.Length;i+=2)req[args[i]]=args[i+1];
        string reply=relay.Handle(req,clock);
        if(reply.StartsWith("{")){
            var data=Json.Read<Dictionary<string,object>>(reply);object issued;
            if(data.TryGetValue("Token",out issued)){tokens[actor]=(string)issued;sessions[actor]=req["session"];}
        }
        return reply;
    }
    static string Digest(string token){
        using(var hash=System.Security.Cryptography.SHA256.Create())return BitConverter.ToString(hash.ComputeHash(System.Text.Encoding.UTF8.GetBytes(token))).Replace("-","");
    }
    // Database and write-ahead log contents in both text encodings SQLite may use.
    static string Stored(string folder){
        var text=new System.Text.StringBuilder();
        foreach(string file in Directory.GetFiles(folder,"relay.db*")){
            using(var f=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))using(var m=new MemoryStream()){
                f.CopyTo(m);var bytes=m.ToArray();
                text.Append(System.Text.Encoding.GetEncoding(28591).GetString(bytes)).Append(System.Text.Encoding.Unicode.GetString(bytes));
            }
        }
        return text.ToString();
    }
    static bool Stopped(params string[] args){
        var req=new Dictionary<string,string>{{"cmd","stop"}};
        for(int i=0;i<args.Length;i+=2)req[args[i]]=args[i+1];
        relay.Stop(req);return true;
    }
    static string Cursor(){return Json.Read<Dictionary<string,object>>(relay.Handle(new Dictionary<string,string>{{"cmd","status"}},clock))["cursor"].ToString();}
    static string Orphan(){return "AgentRelay "+Guid.NewGuid().ToString("N")+" claude-gone test";}
    static System.Diagnostics.Process Worker(){
        return System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping.exe","-n 30 127.0.0.1"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true});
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
            const string restricted="claude-example-guest",codexGuest="codex-example-guest";
            const string a="claude-test1",b="claude-test2",c="codex-test";
            var config=new Settings{GpuProviders=new[]{"claude"},Restricted=new[]{restricted,codexGuest},Leads=new[]{c},GpuLock=Path.Combine(root,"dummy.lock"),ProjectMail=root,
                Roles=new Dictionary<string,string[]>{{"docs",new string[0]},{"builds",new[]{b}}}};
            // The lead line in the roles file grants nothing. Leads come from settings.
            File.WriteAllText(Path.Combine(root,"COORDINATOR.md"),"Coordinator: **Claude Test1**\nCodex lead: **Codex Other**");
            string id;
            string fakeKey=Path.Combine(root,"state","operator.key"),coordinatorKey=Path.Combine(root,"state","coordinator.key");
            using(relay=new Relay(root,config,history,clock)){
                Call("set",a,"now","Models","touch","Workspace","next","Schema","plan","Server","checkpoint","check 2");
                Call("set",b,"now","Source","touch","workspace/api","next","Tape","plan","server/db");
                Call("set",c,"now","Review","touch","Workspace2");
                string lead=File.ReadAllText(coordinatorKey);
                string stored=Stored(Path.Combine(root,"state"));
                Check(tokens[a].Length>=43&&tokens[a]!=tokens[b]&&!stored.Contains(tokens[a])&&stored.Contains(Digest(tokens[a])),"random token stored only as a digest");
                Denied(()=>Raw("heartbeat",a,"session","s-"+a),"write without a token");
                Denied(()=>Raw("heartbeat",a,"session","s-"+a,"token","wrong-token-wrong-token-wrong-token-wrong-t"),"wrong token");
                Denied(()=>Raw("heartbeat",a,"session","s-"+a,"token",tokens[b]),"another agent's token");
                Denied(()=>Raw("inbox",b,"session","s-"+b),"inbox without a token");
                Denied(()=>Raw("inbox",b,"session","s-"+a,"token",tokens[a]),"another agent's inbox");
                Denied(()=>Raw("register",a,"session","other-session"),"live session takeover");
                string replaced=tokens[a];
                tokens[a]=(string)Json.Read<Dictionary<string,object>>(Raw("register",a,"session","s-"+a))["Token"];
                Check(tokens[a]!=replaced,"the same session re-registers while live and gets a new token");
                Check(Refusal(()=>Raw("heartbeat",a,"token",replaced)).Contains("Token does not match"),"the replaced token is refused");
                Check(Json.Read<Agent>(Raw("heartbeat",a,"token",tokens[a])).Name==a,"a token alone implies its session");
                Check(Refusal(()=>Raw("heartbeat",a,"session","other","token",tokens[a])).Contains("--session differs"),"a mismatched session is named in the refusal");
                Check(Json.Read<Agent>(Raw("set",a,"token",tokens[a],"now","Models")).Now=="Models","token-only set on a registered session");
                Check(Call("register",a).Contains("Models")&&!Call("register",a).Contains("Token"),"same session re-registers with its token");
                Denied(()=>Call("report",c,"for",a,"now","wrong"),"a lead reports only on its own provider");
                Call("set","codex-other","now","Own work");
                Denied(()=>Call("report",c,"for","codex-other","now","wrong"),"preserve first-party status");
                Denied(()=>Call("report","codex-other","for","codex-new","now","prep","coordinator",lead),"a lead named only in the roles file has no lead role");
                Check(Call("report",c,"for","codex-new","now","prep").Contains("\"ReportedBy\":\"codex-test\""),"a settings lead reports on its own provider without a key");
                Denied(()=>Call("report",a,"for","claude-new","now","prep"),"report needs the coordinator key");
                Call("report",a,"for","claude-new","now","prep","coordinator",lead);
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
                Denied(()=>Stopped(),"stop without the coordinator key");
                Denied(()=>Stopped("as",c,"session","s-"+c,"token",tokens[c]),"a lead cannot stop the host");
                Denied(()=>Stopped("as",restricted,"coordinator",lead),"a restricted agent cannot stop the host");
                Check(Stopped("coordinator",lead),"stop an empty host with the coordinator key");
                var first=Ask(a,"gpu");var second=Ask(b,"gpu");
                Denied(()=>Stopped("coordinator",lead),"protect active queue from shutdown");
                Check(first.Phase=="waiting"&&second.Phase=="waiting"&&File.ReadAllText(config.GpuLock)=="other","respect legacy");
                File.Delete(config.GpuLock);relay.Tick(clock);
                Check(File.ReadAllText(config.GpuLock).Contains(first.Id),"exclusive create");
                Denied(()=>Call("release",b,"ticket",first.Id,"confirmed","stopped"),"wrong holder");
                Denied(()=>Raw("release",a,"session","s-"+a,"ticket",first.Id,"confirmed","stopped"),"release another agent's ticket without its token");
                Denied(()=>Raw("renew",a,"session","s-"+a,"token",tokens[b],"ticket",first.Id),"renew another agent's ticket with a different token");
                Denied(()=>Raw("cancel",a,"ticket",first.Id),"cancel without a token");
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
                Denied(()=>Call("approve",a,"for",b,"purpose","soak","seconds","600","authorization",lead),"coordinator key grants no operator power");
                Denied(()=>Call("observe",c,"for",restricted,"state","active","coordinator",lead),"a lead observes only its own provider");
                Denied(()=>Call("observe",a,"for",restricted,"state","active"),"the coordinator observes with the coordinator key");
                Check(Call("observe",a,"for",restricted,"state","active","coordinator",lead).Contains("active"),"coordinator observes guest");
                Check(Call("observe",c,"for",codexGuest,"state","active").Contains("active"),"lead observes its own provider's guest with its token");
                Denied(()=>Raw("observe",c,"for",codexGuest,"state","active"),"lead observing needs its token");
                Denied(()=>Call("approve",c,"for",b,"purpose","soak","seconds","600"),"a lead cannot hand out GPU turns");
                Denied(()=>Call("revoke",c,"ticket","none","reason","test"),"a lead cannot revoke");
                Denied(()=>Call("send",c,"to",codexGuest,"subject","in","body","no"),"a lead cannot message a restricted agent");
                Denied(()=>Call("observe",b,"for",restricted,"state","active","coordinator",lead),"no nonlead presence reports");
                Check(Refusal(()=>Raw("observe",b,"for",restricted,"state","active")).Contains("token"),"observe checks the token before the role");
                Check(Refusal(()=>Call("observe",b,"for",restricted,"state","active")).Contains("Only the coordinator or a lead may observe restricted agents."),"observe refusal wording");
                Call("register",restricted,"now","private-test-label","session","private-token");
                var limited=Call("status",a);
                Check(limited.Contains(restricted)&&!limited.Contains("private-test-label")&&!limited.Contains("private-token"),"presence only");
                Denied(()=>Call("set",restricted,"now","private-test-label"),"no guest status");
                Denied(()=>Call("report",a,"for",restricted,"now","task"),"no guest assignment");
                Denied(()=>Ask(restricted,"gpu"),"no guest lock");
                Denied(()=>Call("send",restricted,"to",b,"subject","out","body","no"),"no outbound");
                Denied(()=>Call("send",c,"to",restricted,"subject","in","body","no","authorization",pass,"coordinator",lead),"no codex contact even with any key");
                Denied(()=>Call("send",b,"to",restricted,"subject","in","body","no","coordinator",lead),"non-lead denied");
                Denied(()=>Call("send",a,"to",restricted,"subject","in","body","no"),"must authenticate");
                Denied(()=>Call("send",a,"to",restricted,"subject","in","body","no","authorization",pass),"operator key is not the coordinator key");
                Denied(()=>Raw("send",a,"session","s-"+a,"to",restricted,"subject","in","body","no","coordinator",lead),"coordinator key without the coordinator's token");
                Call("send",a,"to",restricted,"subject","in","body","allowed inbound","coordinator",lead);
                Check(Call("inbox",restricted).Contains("allowed inbound")&&!Call("events",a).Contains("allowed inbound"),"private inbound");
                Denied(()=>Raw("inbox",restricted,"session","private-token"),"restricted inbox without its token");
                Denied(()=>Raw("inbox",restricted,"session","s-"+c,"token",tokens[c]),"codex identity reading a restricted inbox");
                Denied(()=>Raw("register",restricted,"session","another-guest"),"live restricted session takeover");
                var guestAgain=Json.Read<Dictionary<string,object>>(Raw("register",restricted,"session","private-token"));
                Check((string)guestAgain["Token"]!=tokens[restricted],"a restricted agent re-registers from the same session");
                tokens[restricted]=(string)guestAgain["Token"];
                var grant=Json.Read<Ticket>(Call("approve",a,"for",b,"purpose","soak","seconds","600","authorization",pass));
                clock+=2500;
                var soak=Json.Read<Ticket>(Call("request",b,"resource","gpu","purpose","soak","seconds","600","approval",grant.Id));
                Check(soak.Phase=="granted"&&soak.Deadline==clock+600000&&soak.Expires==clock+30000,"long turn still expires without heartbeat");
                Call("release",b,"ticket",soak.Id,"confirmed","stopped");
                Denied(()=>Call("request",b,"resource","gpu","purpose","soak","seconds","600","approval",grant.Id),"approval consumed");
                var self=System.Diagnostics.Process.GetCurrentProcess();
                long selfStart=Relay.StartOf(self.Id);
                Check(selfStart!=0&&Relay.WorkerAlive(new Ticket{Worker=self.Id,WorkerStart=selfStart}),"bound worker alive");
                Check(!Relay.WorkerAlive(new Ticket{Worker=self.Id,WorkerStart=selfStart-1}),"a reused PID is not the bound worker");
                clock+=2100;
                var live=Ask(a,"gpu");
                Denied(()=>Call("renew",a,"ticket",live.Id,"worker","999999999"),"bind only a running process");
                Call("renew",a,"ticket",live.Id,"worker",self.Id.ToString());
                Check(Call("locks",a).Contains("\"Worker\":"+self.Id),"worker bound");
                Denied(()=>Call("release",a,"ticket",live.Id,"confirmed","stopped"),"owner release refused while the worker runs");
                string mark=Cursor();
                Raw("revoke","operator","ticket",live.Id,"reason","override test","confirmed","stopped","authorization",pass);
                Check(!Call("locks",a).Contains(live.Id)&&!File.Exists(config.GpuLock),"override drops a ticket whose worker is alive");
                Check(Call("events",a,"after",mark).Contains("\"workerAlive\":true,\"marker\":\"ours\""),"override records the live worker and marker");
                clock+=2100;
                var foreign=Ask(a,"gpu");
                File.WriteAllText(config.GpuLock,"foreign tool");
                Raw("revoke","operator","ticket",foreign.Id,"reason","test","confirmed","stopped","authorization",pass);
                Check(!Call("locks",a).Contains(foreign.Id)&&File.ReadAllText(config.GpuLock)=="foreign tool","override leaves a foreign marker alone");
                File.WriteAllText(config.GpuLock,Orphan());relay.Tick(clock);
                Check(!File.Exists(config.GpuLock),"orphaned marker removed on tick");
                clock+=2100;
                var job=Ask(a,"gpu");
                using(var child=Worker()){
                    Call("renew",a,"ticket",job.Id,"worker",child.Id.ToString());
                    clock+=31000;relay.Tick(clock);
                    Check(Call("locks",a).Contains("\"Phase\":\"blocked\""),"expired grant with a running worker blocks");
                    child.Kill();child.WaitForExit();
                }
                relay.Tick(clock);
                Check(!Call("locks",a).Contains(job.Id)&&!File.Exists(config.GpuLock),"blocked grant finishes once its bound worker exits");
                clock+=2100;
                var quick=Ask(a,"gpu");
                using(var child=Worker()){
                    Call("renew",a,"ticket",quick.Id,"worker",child.Id.ToString());
                    child.Kill();child.WaitForExit();
                }
                clock+=31000;relay.Tick(clock);
                Check(!Call("locks",a).Contains(quick.Id)&&!File.Exists(config.GpuLock),"grant past its lease finishes when its bound worker has exited");
                string lockPath=config.GpuLock;config.GpuLock="bad\0path";
                relay.Tick(clock);relay.Tick(clock);
                config.GpuLock=lockPath;
                string log=File.ReadAllText(Path.Combine(root,"state","relay.log"));
                Check(log.Split(new[]{"Tick failed"},StringSplitOptions.None).Length==2,"a tick fault is logged once and does not throw");
                Check(Call("status",a).Contains("cursor"),"requests still served after a tick fault");
                Call("heartbeat",b);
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
                Denied(()=>Call("role",b,"action","set","role","review","agents",a+","+b,"coordinator",lead),"only the coordinator changes roles");
                Denied(()=>Call("role",c,"action","set","role","review","agents",b),"a lead cannot change roles");
                Denied(()=>Call("role",a,"action","set","role","review","agents",b),"role changes need the coordinator key");
                Denied(()=>Call("role",a,"action","set","role","review","agents",b+","+restricted,"coordinator",lead),"a restricted agent cannot hold a role");
                Denied(()=>Call("role",a,"action","set","role","lead","agents",b,"coordinator",lead),"reserved roles cannot be assigned");
                Denied(()=>Call("role",a,"action","set","role","Bad Role","agents",b,"coordinator",lead),"role names are checked");
                Denied(()=>Call("set",b,"state","free"),"an agent holding a ticket cannot go free");
                Call("release",b,"ticket",v.Id);
                Call("set",b,"now","Tape work","checkpoint","tape half done");
                Check(Json.Read<Agent>(Call("set",b,"state","free","context-loaded","relay-skill,area:queue")).State=="free","an agent marks itself free");
                clock+=5000;
                var pool=Json.Read<Dictionary<string,object>[]>(Call("free",a));
                Check(pool.Length==1&&(string)pool[0]["name"]==b&&(string)pool[0]["provider"]=="claude"&&Convert.ToInt64(pool[0]["freeFor"])==5000,"free lists provider and time free");
                Check((string)pool[0]["was"]=="Tape work"&&(string)pool[0]["checkpoint"]=="tape half done"&&(string)pool[0]["loaded"]=="relay-skill,area:queue","free lists the last work, its checkpoint and the loaded context");
                Check(!Call("free",a).Contains(restricted),"a restricted agent is never listed as free");
                string roleMark=Cursor();
                Call("role",a,"action","set","role","review","agents",a+","+b+","+c+","+b,"coordinator",lead);
                Check(Call("events",a,"after",roleMark).Contains("role.changed"),"a role change emits an event");
                Check(Call("free",a).Contains("\"name\":\"claude-test2\""),"assigning a role keeps an agent free");
                Call("set",b,"next","Later");
                Check(Call("free",a).Contains("\"name\":\"claude-test2\""),"planning without --now keeps an agent free");
                string roles=Call("roles",b);
                Check(roles.Contains("\"role\":\"review\",\"source\":\"coordinator\"")&&roles.Contains("\"role\":\"builds\",\"source\":\"settings\"")&&roles.Contains("\"role\":\"lead\",\"source\":\"keyed\""),"roles lists settings, coordinator and reserved roles");
                var fan=Json.Read<Dictionary<string,object>>(Call("send",a,"to","role:review","subject","Review","body","please review","request-id","r1"));
                var copies=((System.Collections.IEnumerable)fan["Messages"]).Cast<Dictionary<string,object>>().ToArray();
                Check(copies.Length==2&&(string)copies[0]["To"]==b&&(string)copies[1]["To"]==c,"one copy per holder, deduplicated, without the sender");
                Check(Call("inbox",b).Contains("please review")&&Call("inbox",c).Contains("\"Target\":\"role:review\""),"each holder receives the copy marked with its target");
                var answer=Json.Read<Message>(Call("reply",b,"id",(string)copies[0]["Id"],"body","done","request-id","r2"));
                Check(answer.To==a&&answer.Thread==(string)fan["Thread"]&&answer.Target==null,"a reply to a role copy goes to the sender only, in the same thread");
                Denied(()=>Call("send",a,"to","role:docs","subject","x","body","y"),"an empty role is refused");
                Denied(()=>Call("send",a,"to","role:nobody","subject","x","body","y"),"an unknown role is refused");
                Denied(()=>Call("send",b,"to","role:builds","subject","x","body","y"),"a role held only by the sender is refused");
                Check(Call("send",a,"to","role:free","subject","Job","body","free job").Contains("\"To\":\"claude-test2\""),"role:free reaches free agents");
                Denied(()=>Call("send",b,"to","all","subject","x","body","y","coordinator",lead),"an ordinary agent cannot send to all");
                Denied(()=>Call("send",a,"to","all","subject","x","body","y"),"all needs the coordinator key");
                Denied(()=>Call("send",c,"to","all","subject","x","body","y"),"a lead cannot send to all");
                Denied(()=>Call("send",c,"to","provider:claude","subject","x","body","y"),"a lead broadcasts only to its own provider");
                string everyone=Call("send",a,"to","all","subject","Relay updated","body","read the skill","coordinator",lead);
                Check(everyone.Contains("\"To\":\""+b+"\"")&&everyone.Contains("\"To\":\""+c+"\"")&&everyone.Contains("\"To\":\"codex-other\"")&&!everyone.Contains("\"To\":\""+a+"\"")&&!everyone.Contains("\"To\":\"codex-new\"")&&!everyone.Contains("guest"),"all reaches registered agents except the sender, never restricted ones");
                string codexOnly=Call("send",c,"to","provider:codex","subject","Codex note","body","note");
                Check(codexOnly.Contains("\"To\":\"codex-other\"")&&!codexOnly.Contains("\"To\":\"claude-"),"a lead broadcasts to its own provider");
                var combined=Json.Read<Dictionary<string,object>>(Call("send",a,"to","provider:codex,role:review","subject","Combined","body","x","coordinator",lead));
                Check(((System.Collections.IEnumerable)combined["Messages"]).Cast<object>().Count()==3&&(string)combined["Target"]=="provider:codex,role:review","combined targets are deduplicated");
                var listedAgents=((System.Collections.IEnumerable)Json.Read<Dictionary<string,object>>(Call("status",a))["agents"]).Cast<Dictionary<string,object>>();
                var heldByB=((System.Collections.IEnumerable)listedAgents.First(x=>(string)x["Name"]==b)["Roles"]).Cast<string>().ToArray();
                Check(heldByB.Contains("review")&&heldByB.Contains("builds"),"status shows each agent's roles");
                string page=File.ReadAllText(Path.Combine(root,"board.js"));
                Check(page.Contains("\"roleHolders\"")&&page.Contains("\"role\":\"review\"")&&page.Contains("\"free\":[{\"name\":\"claude-test2\""),"the board carries roles and free agents");
                Check(Json.Read<Agent>(Call("set",b,"now","Back to work")).FreeSince==0&&!Call("free",a).Contains("claude-test2"),"set --now gives work and ends free");
                Call("done",c);
                const string drifter="claude-drifter";
                Call("set",drifter,"now","Idle soon");
                string old=tokens[drifter];
                var held=Ask(drifter,"gpu");
                clock+=91000;relay.Tick(clock);
                Check(Call("locks",a).Contains("blocked"),"expired GPU grant stays blocked");
                Denied(()=>Raw("register",drifter,"session","new-session"),"takeover while the old session holds a ticket");
                Raw("revoke","operator","ticket",held.Id,"reason","test","confirmed","stopped","authorization",pass);
                var taken=Json.Read<Dictionary<string,object>>(Raw("register",drifter,"session","new-session"));
                Denied(()=>Raw("heartbeat",drifter,"session","s-"+drifter,"token",old),"old token invalid after takeover");
                Denied(()=>Raw("heartbeat",drifter,"session","new-session","token",old),"old token invalid for the new session");
                Raw("heartbeat",drifter,"session","new-session","token",(string)taken["Token"]);
                Check(Json.Read<Agent>(Raw("set",drifter,"session","new-session","token",(string)taken["Token"],"now","Resumed")).Now=="Resumed","takeover after expiry with no tickets");
            }
            File.WriteAllText(config.GpuLock,Orphan());
            clock+=2000;
            Ticket kept;
            using(relay=new Relay(root,config,history,clock)){
                Check(!File.Exists(config.GpuLock),"orphaned marker removed at startup");
                string interrupted=Call("recovery",a);
                Check(interrupted.Contains("Schema")&&!interrupted.Contains("\"Name\":\"codex-test\""),"interrupted checkpoint");
                Check(Call("messages",b).Contains("sample body"),"durable inbox");
                Check(Json.Read<Message>(Call("read",b,"id",id)).ReadAt.HasValue,"explicit read");
                Check(Json.Read<Message>(Call("reply",b,"id",id,"body","reply")).Thread==id,"reply");
                Check(Call("events",a).Contains("mail.read"),"cursor replay");
                Check(!Call("events",a,"after","999999").Contains("mail.read"),"cursor lower bound");
                Check(Call("roles",a).Contains("\"role\":\"review\",\"source\":\"coordinator\""),"role assignments persist across a restart");
                Denied(()=>Call("role",a,"action","clear","role","builds","coordinator",File.ReadAllText(coordinatorKey)),"clear needs a coordinator assignment");
                Call("role",a,"action","clear","role","review","coordinator",File.ReadAllText(coordinatorKey));
                Check(!Call("roles",a).Contains("\"role\":\"review\""),"clearing returns a role to its settings entry");
                Check(Json.Read<Agent>(Call("heartbeat",b)).Name==b,"heartbeat resumes within the grace after an orderly restart");
                clock+=121000;relay.Tick(clock);
                Denied(()=>Call("heartbeat",a),"work not resumed within the grace is interrupted");
                Check(Json.Read<Agent>(Call("heartbeat",b)).Name==b,"a session that resumed keeps working after the grace");
                string key2=File.ReadAllText(coordinatorKey);
                var first=Json.Read<Message>(Call("send",a,"to",b,"subject","Plan","body","old plan"));
                clock+=60000;
                var second=Json.Read<Message>(Call("send",a,"to",b,"subject","Plan","body","new plan","supersedes",first.Id));
                var box=Box(b);
                Check((string)box[0]["Id"]==second.Id&&Convert.ToInt64(box[0]["Age"])==0&&(string)box[0]["State"]=="unread","inbox lists newest first with age and state");
                Check(!box.Any(x=>(string)x["Id"]==first.Id),"superseded mail is hidden by default");
                var old=Box(b,"all","true").First(x=>(string)x["Id"]==first.Id);
                Check((string)old["State"]=="superseded"&&(string)old["SupersededBy"]==second.Id&&Convert.ToInt64(old["Age"])==60000,"superseded mail points to its replacement");
                Denied(()=>Call("supersede",c,"id",second.Id),"only the sender supersedes");
                Denied(()=>Call("reply",b,"id",second.Id,"body","x","supersedes",first.Id),"supersede only with send");
                var fromB=Json.Read<Message>(Call("send",b,"to",c,"subject","Note","body","note"));
                Denied(()=>Call("supersede",a,"id",fromB.Id),"superseding another sender's mail needs the coordinator key");
                Call("supersede",a,"id",fromB.Id,"coordinator",key2);
                Check((string)Box(c,"all","true").First(x=>(string)x["Id"]==fromB.Id)["State"]=="superseded","the coordinator supersedes any message");
                var both=Json.Read<Dictionary<string,object>>(Call("send",a,"to",b+","+c,"subject","Both","body","to both"));
                Call("supersede",a,"id",(string)((System.Collections.IEnumerable)both["Messages"]).Cast<Dictionary<string,object>>().First()["Id"]);
                Check(!Call("inbox",c).Contains("to both")&&!Call("inbox",b).Contains("to both"),"superseding one broadcast copy covers every copy");
                Denied(()=>Call("send",a,"to",b,"subject","x","body","y","expires","0"),"expiry must be positive");
                Call("send",a,"to",b,"subject","Soon","body","short lived","expires","1");
                Call("read",b,"id",second.Id);
                Check(!Box(b,"unread","true").Any(x=>(string)x["Id"]==second.Id)&&Box(b).Any(x=>(string)x["Id"]==second.Id),"unread hides read mail");
                clock+=2*3600000;
                Check(!Call("inbox",b).Contains("short lived")&&Box(b,"all","true").Any(x=>(string)x["State"]=="expired"),"expired mail is hidden by default");
                var recent=Json.Read<Message>(Call("send",a,"to",b,"subject","Recent","body","recent"));
                var lately=Box(b,"since","1");
                Check(lately.Length==1&&(string)lately[0]["Id"]==recent.Id,"since keeps mail from the last hours");
                Check(Convert.ToInt32(Json.Read<Dictionary<string,object>>(Call("inbox",b))["hidden"])>=3,"hidden counts what the filters left out");
                Call("heartbeat",b);
                kept=Ask(b,"gpu");
                Call("renew",b,"ticket",kept.Id,"worker",System.Diagnostics.Process.GetCurrentProcess().Id.ToString());
            }
            clock+=2000;
            using(relay=new Relay(root,config,Recovery.Classify(new List<Mark>{new Mark(clock-1000,12)}),clock)){
                string held=Call("locks",b);
                Check(held.Contains(kept.Id)&&held.Contains("\"Phase\":\"blocked\"")&&held.Contains("\"Worker\":0")&&File.Exists(config.GpuLock),"a Windows restart clears worker bindings and keeps the grant blocked");
                Raw("revoke","operator","ticket",kept.Id,"reason","test","confirmed","stopped","authorization",File.ReadAllText(fakeKey));
                Check(!File.Exists(config.GpuLock),"override after a restart removes our marker");
            }
            string root2=Path.Combine(root,"usage-check");Directory.CreateDirectory(root2);
            var cfg2=new Settings{GpuProviders=new[]{"claude"},GpuLock=Path.Combine(root2,"gpu.lock"),ProjectMail=root2};
            File.WriteAllText(Path.Combine(root2,"goals.json"),"[{\"title\":\"Ship\",\"state\":\"active\",\"owners\":[\"claude-busy\"]}]");
            using(relay=new Relay(root2,cfg2,history,clock)){
                const string busy="claude-busy",idle="claude-idle",flaky="claude-flaky";
                Call("set",busy,"now","Long job","context","85");
                Call("set",idle,"state","free","context-loaded","docs");
                Call("set",flaky,"now","Fragile");
                string op2=File.ReadAllText(Path.Combine(root2,"state","operator.key"));
                for(int i=0;i<3;i++){
                    var tk=Ask(flaky,"gpu");
                    clock+=31000;relay.Tick(clock);
                    Raw("revoke","operator","ticket",tk.Id,"reason","test","confirmed","stopped","authorization",op2);
                    clock+=2100;Call("heartbeat",flaky);
                }
                for(int minute=0;minute<125;minute++){
                    clock+=60000;
                    if(minute==10)File.WriteAllText(Path.Combine(root2,"activity.js"),"window.activity={\"at\":"+clock+",\"rows\":{\"claude\":[{\"name\":\"Busy\",\"bins\":[{\"total\":500}]}]}};");
                    Call("heartbeat",busy,"context","90");Call("heartbeat",idle);Call("heartbeat",flaky);
                    relay.Tick(clock);
                }
                var hist=Json.Read<Dictionary<string,object>>(Call("usage",busy,"agent",busy,"since","3"));
                var samples=((System.Collections.IEnumerable)hist["samples"]).Cast<Dictionary<string,object>>().ToArray();
                Check(samples.Length==8&&samples.All(x=>Convert.ToInt32(x["Heartbeats"])>0&&Convert.ToInt64(x["Working"])>0&&Convert.ToDouble(x["Context"])==90),"15-minute samples record heartbeats, working time and context");
                Check(samples.Count(x=>x["Tokens"]!=null&&Convert.ToInt64(x["Tokens"])==500)==1,"samples take fresh provider token counts from the collector");
                Check(Json.Of(hist["goals"]).Contains("\"title\":\"Ship\""),"the usage view lists the goals an agent owns");
                var idleSamples=((System.Collections.IEnumerable)Json.Read<Dictionary<string,object>>(Call("usage",idle,"agent",idle))["samples"]).Cast<Dictionary<string,object>>().ToArray();
                Check(idleSamples.Length==8&&Convert.ToInt64(idleSamples[3]["Free"])==Interval15&&Convert.ToInt64(idleSamples[3]["Working"])==0,"free time is sampled");
                Denied(()=>Call("usage",busy,"agent",busy,"since","200"),"the usage window is at most a week");
                string cands=Call("candidates",busy);
                Check(cands.Contains("\"name\":\"claude-busy\",\"reasons\":[\"context at or above 80% for 2"),"long high context makes a retirement candidate");
                Check(cands.Contains("\"name\":\"claude-idle\",\"reasons\":[\"free for 2"),"long free time makes a retirement candidate");
                Check(cands.Contains("\"name\":\"claude-flaky\",\"reasons\":[\"blocked 3 times in 24 h\"]"),"repeated blocked work makes a retirement candidate");
                string board2=File.ReadAllText(Path.Combine(root2,"board.js"));
                Check(board2.Contains("\"usage\":{\"series\":{\"claude-busy\":[{")&&board2.Contains("\"candidates\":[{"),"the board carries usage series and candidates");
                clock+=8*86400000L;
                Call("heartbeat",busy);
                var pruned=((System.Collections.IEnumerable)Json.Read<Dictionary<string,object>>(Call("usage",busy,"agent",busy,"since","168"))["samples"]).Cast<object>().Count();
                Check(pruned==1,"samples older than a week are pruned");
            }
            var parsed=Program.Parse(new[]{"send","--to","claude-y","--body","--- summary ---","--subject","--force note"});
            Check(parsed["body"]=="--- summary ---"&&parsed["subject"]=="--force note","a value that starts with -- is kept verbatim");
            Check(Refused(()=>Program.Parse(new[]{"set","--now"})),"a key without a value is refused");
            var flags=Program.Parse(new[]{"inbox","--unread","--since","2","--all"});
            Check(flags["unread"]=="true"&&flags["since"]=="2"&&flags["all"]=="true","only known switches take no value");
            var words=Program.Parse(new[]{"role","set","docs","claude-a,claude-b","--as","claude-x"});
            Check(words["action"]=="set"&&words["role"]=="docs"&&words["agents"]=="claude-a,claude-b"&&words["as"]=="claude-x","role takes positional words");
            string root3=Path.Combine(root,"safety-check"),root3b=Path.Combine(root,"leads-check");
            Directory.CreateDirectory(root3);Directory.CreateDirectory(root3b);
            const string guest3="claude-guest3",co="claude-co",ax="claude-x",ay="claude-y",lead3="codex-lead3",other3="codex-other3";
            Check(Refused(()=>{using(new Relay(root3b,new Settings{Restricted=new[]{guest3},Leads=new[]{guest3},GpuLock=Path.Combine(root3b,"gpu.lock"),ProjectMail=root3b},history,clock)){}}),"a restricted name in Leads is refused at startup");
            var cfg3=new Settings{GpuProviders=new[]{"claude"},Restricted=new[]{guest3},Leads=new[]{lead3},GpuLock=Path.Combine(root3,"gpu.lock"),ProjectMail=root3};
            string roles3=Path.Combine(root3,"COORDINATOR.md");
            File.WriteAllText(roles3,"Coordinator: **Claude Co**");
            using(relay=new Relay(root3,cfg3,history,clock)){
                foreach(string n in new[]{co,ax,ay,lead3,other3})Call("set",n,"now","work "+n);
                Call("register",guest3);
                string ck=File.ReadAllText(Path.Combine(root3,"state","coordinator.key")),opk=File.ReadAllText(Path.Combine(root3,"state","operator.key"));
                Check(Refused(()=>Call("heartbeat",ax,"bogus","1")),"the host refuses an unknown parameter");
                File.WriteAllText(roles3,"Coordinator: **Claude Guest3**");
                Check(Refused(()=>Call("send",ax,"to","role:coordinator","subject","s","body","b"))&&!Call("inbox",guest3).Contains("\"From\":\"claude-x\""),"role:coordinator never reaches a restricted agent");
                Check(!Call("roles",ax).Contains(guest3),"restricted agents hold no reserved role");
                File.WriteAllText(roles3,"Coordinator: **Claude Co**");
                Check(Refused(()=>Call("send",ax,"to",ay+","+guest3,"subject","s","body","b")),"a restricted name in a comma list is refused");
                Check(Refused(()=>Call("send",lead3,"to","provider:codex-\nfrom: forged,"+other3,"subject","s","body","b")),"a forged provider address is refused");
                Check(Refused(()=>Call("send",lead3,"to","provider:codexx","subject","s","body","b")),"an unknown provider is refused");
                Check((string)Json.Read<Dictionary<string,object>>(Call("send",ax,"to"," "+ay+" , "+co+" ","subject","s","body","b"))["Target"]==ay+","+co,"the stored target is normalised");
                var publish=typeof(Relay).GetMethod("Publish",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance);
                var reads=typeof(Relay).GetField("usageReads",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance);
                publish.Invoke(relay,null);
                int before=reads==null?-1:(int)reads.GetValue(relay);
                publish.Invoke(relay,null);publish.Invoke(relay,null);
                Check(reads!=null&&(int)reads.GetValue(relay)==before,"a publish between samples reads no usage samples");
                Check(Json.Read<Message>(Call("send",co,"to",ay,"subject","k","body","keyed","coordinator",ck)).Authority=="coordinator","keyed coordinator mail is stamped");
                Check(Json.Read<Message>(Call("send",co,"to",ay,"subject","k","body","unkeyed")).Authority==null,"coordinator mail without the key is not stamped");
                var fromLead=Json.Read<Message>(Call("send",lead3,"to",other3,"subject","k","body","lead"));
                Check(fromLead.Authority=="lead"&&Json.Read<Message>(Call("send",ax,"to",ay,"subject","k","body","plain")).Authority==null,"lead mail is stamped and other mail is not");
                var keyed=Box(ay).First(m=>(string)m["Body"]=="keyed");
                Check(File.ReadAllText(Path.Combine(root3,"state","mail",ay,"relay-"+keyed["Id"]+"-from-"+co+".md")).Contains("\nauthority: coordinator\n"),"exported mail carries the stamp");
                var m0=Json.Read<Message>(Call("send",ax,"to",ay,"subject","first","body","oldest unread"));
                for(int i=0;i<100;i++)Call("send",ax,"to",ay,"subject","n","body","short "+i,"expires","1");
                clock+=2*3600000;
                Check(Box(ay).Any(m=>(string)m["Id"]==m0.Id),"the inbox limit applies after the filters");
                var oldG=Json.Read<Message>(Call("send",co,"to",guest3,"subject","g","body","old instruction","coordinator",ck));
                string mark=Cursor();
                Call("send",co,"to",guest3,"subject","g","body","new instruction","coordinator",ck,"supersedes",oldG.Id);
                string guestBox=Call("inbox",guest3);
                Check(guestBox.Contains("\"State\":\"unread\"")&&guestBox.Contains("new instruction")&&!guestBox.Contains("old instruction"),"a restricted inbox hides superseded mail and shows age and state");
                Check(!Events(ax,mark).Contains(oldG.Id),"superseding restricted mail leaves no trace in public events");
                var pair=((System.Collections.IEnumerable)Json.Read<Dictionary<string,object>>(Call("send",ax,"to",ay+","+co,"subject","p","body","pair"))["Messages"]).Cast<Dictionary<string,object>>().Select(m=>(string)m["Id"]).ToArray();
                mark=Cursor();
                Call("supersede",ax,"id",pair[0]);
                string superseded=Events(ax,mark);
                Check(superseded.Contains("\"Copies\":[")&&superseded.Contains(pair[0])&&superseded.Contains(pair[1]),"the supersede event lists every copy");
                var opMail=Json.Read<Message>(Raw("send","operator","to",guest3,"subject","op","body","operator note","authorization",opk));
                Check(opMail.Authority=="operator"&&!Refused(()=>Raw("supersede","operator","id",opMail.Id,"authorization",opk)),"the operator supersedes its own mail");
                Check(Refused(()=>Raw("supersede","operator","id",opMail.Id,"authorization",opk)),"superseding twice is refused");
                File.WriteAllText(Path.Combine(root3,"activity.js"),"window.activity={\"at\":"+clock+",\"rows\":{\"claude\":[{\"name\":\"X\",\"bins\":[]}],\"codex\":{\"bad\":1}}};");
                Call("heartbeat",ax);
                clock+=Interval15;relay.Tick(clock);
                Check(((System.Collections.IEnumerable)Json.Read<Dictionary<string,object>>(Call("usage",ax,"agent",ax,"since","0.1"))["samples"]).Cast<object>().Count()==1,"a malformed collector file does not stop sampling");
                const string z1="claude-z1",z2="claude-z2",z3="claude-z3",f1="claude-f1";
                Call("set",z1,"now","stale reading","context","90");Call("set",z2,"now","leaves","context","90");Call("set",z3,"now","full","context","90");
                for(int minute=0;minute<75;minute++){
                    clock+=60000;
                    Call("heartbeat",z1);Call("heartbeat",z2,"context","90");Call("heartbeat",z3,"context","90");relay.Tick(clock);
                }
                Call("leave",z2);
                string cands=Call("candidates",ax);
                Check(cands.Contains("\"name\":\"claude-z3\",\"reasons\":[\"context"),"fresh high context still makes a candidate");
                Check(!cands.Contains("claude-z1"),"an old context reading is not carried forward");
                Check(!cands.Contains("claude-z2"),"an agent that left is not a context candidate");
                Call("set",f1,"state","free","context-loaded","docs");
                clock+=100000;
                var reborn=Json.Read<Agent>(Raw("register",f1,"session","s-f1-again"));
                Check(reborn.State!="free"&&reborn.FreeSince==0,"a new session does not inherit free");
                Check(Refused(()=>Call("send",ax,"to",ay+"\n","subject","s","body","b")),"a newline in an address is refused");
                Check(!Refused(()=>Call("send",ax,"to",ay,"subject","after","body","after")),"mail after a refused address still sends");
                var store=(Store)typeof(Relay).GetField("db",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance).GetValue(relay);
                string badId=Guid.NewGuid().ToString("N");
                store.Run("INSERT INTO mail(id,recipient,data) VALUES(?,?,?)",badId,"bad name",Json.Of(new Message{Id=badId,From=ax,To="bad name",Subject="s",Body="b",Thread=badId,At=clock}));
                Check(!Refused(()=>Call("send",ax,"to",ay,"subject","after bad","body","after bad"))&&File.ReadAllText(Path.Combine(root3,"state","relay.log")).Contains("Mail "+badId+" cannot be exported"),"one bad mail row cannot block export");
            }
            for(int i=0;i<3;i++)using(relay=new Relay(root3,cfg3,history,clock)){clock+=121000;relay.Tick(clock);clock+=Interval15;relay.Tick(clock);}
            using(relay=new Relay(root3,cfg3,history,clock))
                Check(!Call("candidates",ax).Contains("\"name\":\"claude-co\""),"host restarts are not counted against an agent");
            Denied(()=>new Relay(root,new Settings{Restricted=new[]{restricted},Roles=new Dictionary<string,string[]>{{"docs",new[]{restricted}}},GpuLock=config.GpuLock,ProjectMail=root},history,clock),"settings cannot give a restricted agent a role");
            Denied(()=>new Relay(root,new Settings{Roles=new Dictionary<string,string[]>{{"free",new[]{b}}},GpuLock=config.GpuLock,ProjectMail=root},history,clock),"settings cannot define a reserved role");
            Console.WriteLine(total+" scratch checks passed");
        }finally{
            if(Path.GetDirectoryName(root).TrimEnd('\\')==Path.GetTempPath().TrimEnd('\\')&&Path.GetFileName(root).StartsWith("relay-check-"))Directory.Delete(root,true);
        }
    }
 }
}
