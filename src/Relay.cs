using System;
using System.Text;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AgentRelay {
 internal sealed partial class Relay : IDisposable {
    readonly string root,folder;
    Store db;
    State s;
    Settings settings;
    long now,lastBoard,lastScan,grace;
    bool changed;
    string restart;
    // After an orderly stop, sessions have this long to heartbeat before their work is marked interrupted.
    const int Grace=120000;
    List<Boot> history;
    string AdminFile{get{return Path.Combine(folder,"operator.key");}}
    string CoordinatorFile{get{return Path.Combine(folder,"coordinator.key");}}
    public static long Time(){return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();}
    public static void Log(string dir,string text){
        try{File.AppendAllText(Path.Combine(dir,"relay.log"),DateTime.UtcNow.ToString("o")+" "+text+Environment.NewLine);}catch{}
    }
    public Relay(string dir,Settings config,List<Boot> boots,long time){
        root=dir; folder=Path.Combine(dir,"state"); settings=config;history=boots;now=time;
        foreach(var pair in settings.Roles)
            if(Keyed.Contains(RoleName(pair.Key))||pair.Value==null||pair.Value.Any(n=>Restricted(Valid(n))))
                throw new ArgumentException("Check Roles in settings.json: role "+pair.Key+" needs agent names, none restricted, and cannot be a reserved role");
        foreach(string lead in settings.Leads)
            if(Restricted(Valid(lead)))throw new ArgumentException("Check Leads in settings.json: "+lead+" is restricted");
        db=new Store(folder);
        if(!File.Exists(AdminFile))Json.Save(AdminFile,Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N"));
        if(!File.Exists(CoordinatorFile))Json.Save(CoordinatorFile,Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N"));
        Load();
        foreach(var name in settings.Restricted)s.Agents.Remove(Valid(name));
        // An agent made restricted since the coordinator assigned it a role gives the role up.
        foreach(var role in s.Roles.Keys.ToArray()){
            var kept=s.Roles[role].Where(n=>!Restricted(n)).ToArray();
            if(kept.Length==0)s.Roles.Remove(role);else s.Roles[role]=kept;
        }
        long boot=history.Count>0?history[0].At:0;
        bool rebooted=boot>s.Started,orderly=s.Started!=0&&!rebooted&&s.Orderly;
        restart=s.Started==0?"first launch":rebooted?"Windows restart · "+history[0].Kind:
          s.Orderly?"relay stopped normally":boot==0?"unclean relay exit · Windows history unknown":"unclean relay exit on same boot";
        db.Run("BEGIN IMMEDIATE");
        if(orderly)grace=time+Grace;else Interrupt(Int64.MaxValue);
        // Old sessions never resume or inherit GPU permission on startup. A grant still in its granting phase was never seen as granted.
        foreach(var t in s.Tickets.ToArray()){
            // Process IDs from an earlier Windows session name nothing.
            if(rebooted){t.Worker=0;t.WorkerStart=0;}
            if(t.Phase=="granting")t.Phase="waiting";
            if(t.Phase=="waiting")Finish(t,"restart-cancel");
            else if(t.Resource=="gpu"||WorkerAlive(t))t.Phase="blocked";
            else Finish(t,"restart-expiry");
        }
        s.Approvals.Clear();s.Started=time;s.BootAt=boot;s.Orderly=false;
        Event("relay.started","relay",new{restart,boot});Commit();
        Sweep();Export();Publish();
    }
    // Marks work of sessions not seen since the given time as interrupted, and other entries offline.
    void Interrupt(long since){
        foreach(var a in s.Agents.Values.Where(x=>x.Seen<since)){
            if(a.Now!=""&&a.ReportedBy==null)a.Interrupted=true;
            else a.State="offline";
        }
        changed=true;
    }
    void Load(){
        var json=db.Run("SELECT data FROM snapshot WHERE id=1").FirstOrDefault();
        s=json==null?new State():Json.Read<State>(json);
    }
    void Commit(){
        db.Run("INSERT OR REPLACE INTO snapshot(id,data) VALUES(1,?)",Json.Of(s));db.Run("COMMIT");
    }
    void Event(string type,string actor,object details){
        db.Run("INSERT INTO events(data) VALUES(?)",Json.Of(new {at=now,type,actor,details}));
        changed=true;
    }
    long Cursor(){return Int64.Parse(db.Run("SELECT IFNULL(MAX(seq),0) FROM events")[0]);}
    object Events(Dictionary<string,string> opts){
        long after;if(!Int64.TryParse(Arg(opts,"after","0"),out after)||after<0)throw new ArgumentException("Invalid cursor");
        var rows=db.Run("SELECT seq||':'||data FROM events WHERE seq>CAST(? AS INTEGER) ORDER BY seq LIMIT 100",after.ToString());
        var items=new List<object>();
        foreach(var r in rows){int p=r.IndexOf(':');after=Int64.Parse(r.Substring(0,p));items.Add(new{seq=after,entry=Json.Read<object>(r.Substring(p+1))});}
        return new{cursor=after,events=items};
    }
    object RecoveryView(){
        return new{restart,history,interrupted=s.Agents.Values.Where(x=>x.Interrupted||x.ReportedBy==null&&!x.Live(now)&&x.Now!="").ToArray(),
           blocked=s.Tickets.Where(x=>x.Phase=="blocked").ToArray(),pendingMail=db.Run("SELECT COUNT(*) FROM mail WHERE exported=0")[0]};
    }
    void Publish(){
        try{
            var data=new{board=Board(),recovery=RecoveryView(),goals=ReadData("goals.json"),collector=ReadData("state/meter.json"),usage=new{series=SeriesToken,candidates=Candidates()}};
            Json.Save(Path.Combine(root,"board.js"),"window.relay="+Json.Of(data).Replace("\""+SeriesToken+"\"",Series())+";\n");
            var map=Json.Of(s.Agents.Values.Where(x=>!String.IsNullOrEmpty(x.Session)).ToDictionary(x=>x.Session,x=>x.Name));
            string bindings=Path.Combine(folder,"bindings.json");
            if(!File.Exists(bindings)||File.ReadAllText(bindings)!=map)Json.Save(bindings,map);
            lastBoard=now;changed=false;
        }catch(IOException){ }catch(UnauthorizedAccessException){ }
    }
    // A failed tick is logged once per distinct fault and never stops the host.
    public void Tick(long time){Guard("Tick",()=>Step(time));}
    readonly Dictionary<string,string> faults=new Dictionary<string,string>();
    // Runs one periodic job. A fault is logged once while it repeats and does not stop the other jobs.
    void Guard(string job,Action work){
        string last;faults.TryGetValue(job,out last);
        try{work();faults.Remove(job);}
        catch(Exception e){
            if(e.Message!=last)Log(folder,job+" failed "+e);
            faults[job]=e.Message;
        }
    }
    void Step(long time){
        now=time;Account();
        if(grace!=0&&now>=grace){
            grace=0;db.Run("BEGIN IMMEDIATE");
            try{Interrupt(s.Started);Commit();}catch{Rollback();throw;}
        }
        if(s.Tickets.Count!=0){
            db.Run("BEGIN IMMEDIATE");
            try{var prev=Json.Of(s.Tickets);QueueTick();if(Json.Of(s.Tickets)!=prev)Commit();else db.Run("ROLLBACK");}
            catch{Rollback();throw;}
        }
        Sweep();Grant();
        if(now-lastScan>=15000){lastScan=now;Guard("Export",Export);Guard("Legacy watch",WatchLegacy);}
        if(changed||now-lastBoard>=30000)Guard("Publish",Publish);
        Guard("Usage sampling",SampleUsage);
    }
    readonly Dictionary<string,HashSet<string>> legacyNames=new Dictionary<string,HashSet<string>>();
    void WatchLegacy(){
        foreach(var a in s.Agents.Values.Where(a=>a.Live(now))){
            try{
                var current=new HashSet<string>(Directory.EnumerateFiles(Path.Combine(settings.ProjectMail,Valid(a.Name)),"*.md")
                    .Select(Path.GetFileName).Where(f=>!f.StartsWith("relay-")&&!settings.Restricted.Any(id=>f.IndexOf(id,StringComparison.OrdinalIgnoreCase)>=0)),StringComparer.OrdinalIgnoreCase);
                HashSet<string> old;
                if(legacyNames.TryGetValue(a.Name,out old))foreach(string file in current.Except(old))Event("mail.legacy",a.Name,file);
                legacyNames[a.Name]=current;
            }catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
    string OutFolder(string who){
        return Path.Combine(settings.ExportProjectMail?settings.ProjectMail:Path.Combine(folder,"mail"),Valid(who));
    }
    // Writes pending mail to disk. A busy file is retried later. A row that can never be written is marked 2 and logged,
    // so it cannot block later mail.
    void Export(){
        foreach(string id in db.Run("SELECT id FROM mail WHERE exported=0 LIMIT 100")){
            try{
                Message m=Json.Read<Message>(db.Run("SELECT data FROM mail WHERE id=?",id)[0]);
                string d=OutFolder(m.To);Directory.CreateDirectory(d);
                string file=Path.Combine(d,"relay-"+m.Id+"-from-"+m.From+".md");
                string text="---\nfrom: "+m.From+"\nto: "+m.To+(m.Target==null?"":"\ntarget: "+m.Target)+(m.Authority==null?"":"\nauthority: "+m.Authority)+
                    "\ntime: "+DateTimeOffset.FromUnixTimeMilliseconds(m.At).UtcDateTime.ToString("o")+
                    "\nsubject: "+m.Subject+"\nid: "+m.Id+"\nthread: "+m.Thread+"\n---\n"+m.Body+"\n";
                if(!File.Exists(file))Json.Save(file,text);
                if(File.ReadAllText(file)==text)db.Run("UPDATE mail SET exported=1 WHERE id=?",m.Id);
            }catch(IOException){}catch(UnauthorizedAccessException){}
            catch(Exception e){
                db.Run("UPDATE mail SET exported=2 WHERE id=?",id);
                Log(folder,"Mail "+id+" cannot be exported: "+e.Message);
            }
        }
    }
    string MailState(Message m){
        return m.SupersededAt.HasValue?"superseded":m.Expires.HasValue&&now>=m.Expires.Value?"expired":m.ReadAt.HasValue?"read":"unread";
    }
    // Newest first, each with its Age in milliseconds and its State. Superseded and expired mail is hidden unless all is true.
    // unread keeps only unread mail; since keeps mail from the last given hours. Hidden counts what the filters left out,
    // and more counts matching mail past the first 100.
    object Inbox(string who,Dictionary<string,string> p){
        double hours=0;
        if(p.ContainsKey("since")&&(!Double.TryParse(p["since"],System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out hours)||!(hours>0)))throw new ArgumentException("--since takes a positive number of hours");
        bool all=Arg(p,"all")=="true",unread=Arg(p,"unread")=="true";
        var items=db.Run("SELECT data FROM mail WHERE recipient=? ORDER BY rowid DESC",who).Select(x=>Json.Read<Message>(x)).ToArray();
        var matched=items.Select(m=>new{m,state=MailState(m)})
            .Where(x=>(all||x.state=="unread"||x.state=="read")&&(!unread||x.state=="unread")&&(hours==0||x.m.At>=now-(long)(hours*3600000))).ToArray();
        var mail=matched.Take(100).Select(x=>{var d=Json.Read<Dictionary<string,object>>(Json.Of(x.m));d["Age"]=now-x.m.At;d["State"]=x.state;return d;}).ToArray();
        var legacy=new List<object>();string status="available";
        string path=Path.Combine(settings.ProjectMail,Valid(who));
        try {
            foreach(var f in new DirectoryInfo(path).GetFiles("*.md").Where(x=>!x.Name.StartsWith("relay-")&&!settings.Restricted.Any(id=>x.Name.IndexOf(id,StringComparison.OrdinalIgnoreCase)>=0)).OrderByDescending(x=>x.LastWriteTimeUtc).Take(100)){
                legacy.Add(new {file=f.Name,at=new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds()});
            }
        } catch(IOException){status="unavailable";}catch(UnauthorizedAccessException){status="unavailable";}
        return new {mail,hidden=items.Length-matched.Length,more=matched.Length-mail.Length,legacy,status};
    }
    // Marks a message superseded, and every copy of the same broadcast with it. Only its sender (the operator with its key),
    // or the coordinator with its key, may. The event lists each copy; copies to restricted agents never appear in it.
    void Supersede(string actor,Dictionary<string,string> p,string id,string by){
        string data=db.Run("SELECT data FROM mail WHERE id=?",id).FirstOrDefault();
        if(data==null)throw new ArgumentException("Unknown message "+id);
        var old=Json.Read<Message>(data);
        bool own=old.From==actor&&(actor!=settings.OperatorName||Operator(actor,p));
        if(!own&&!Coordinator(actor,p))throw new ArgumentException("Only the sender, or the coordinator with its key, may supersede a message");
        var rows=old.Target==null?new List<string>{data}:db.Run("SELECT data FROM mail WHERE data LIKE ?","%\"Thread\":\""+old.Thread+"\"%");
        var copies=new List<object>();int marked=0;
        foreach(string row in rows){
            var m=Json.Read<Message>(row);
            if(m.SupersededAt.HasValue||m.Target!=old.Target||m.From!=old.From||m.At!=old.At)continue;
            m.SupersededAt=now;m.SupersededBy=by;db.Run("UPDATE mail SET data=? WHERE id=?",Json.Of(m),m.Id);marked++;
            if(!Restricted(m.To))copies.Add(new{m.Id,m.To});
        }
        if(marked==0)throw new ArgumentException("Message already superseded");
        if(copies.Count>0)Event("mail.superseded",actor,new{Copies=copies,By=by,old.Thread,old.Target});
    }
    // The relay's stamp on outgoing mail: coordinator or operator when sent with that key, lead for a lead in settings.
    string Authority(string actor,Dictionary<string,string> p){
        if(actor==settings.OperatorName)return Operator(actor,p)?"operator":null;
        if(Coordinator(actor,p))return "coordinator";
        return settings.Leads.Contains(actor)?"lead":null;
    }
    object Post(string command,string actor,Dictionary<string,string> p){
        if(command=="read"){
            string id=Need(p,"id"),data=db.Run("SELECT data FROM mail WHERE id=? AND recipient=?",id,actor).FirstOrDefault();
            if(data==null)throw new ArgumentException("Message missing or wrong recipient");
            var old=Json.Read<Message>(data);
            if(!old.ReadAt.HasValue){
                old.ReadAt=now;db.Run("UPDATE mail SET data=? WHERE id=?",Json.Of(old),id);
                Event("mail.read",actor,new {old.Id,old.From,old.Thread});
            }
            return old;
        }
        string key=Guid.NewGuid().ToString("N"),to=One(Arg(p,"to")),subject=One(Arg(p,"subject")),thread=key,authority=Authority(actor,p);
        long? expires=null;double hours;
        if(p.ContainsKey("expires")){
            if(!Double.TryParse(p["expires"],System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out hours)||!(hours>0&&hours<=720))throw new ArgumentException("--expires takes more than 0 and up to 720 hours");
            expires=now+(long)(hours*3600000);
        }
        if(command!="send"&&p.ContainsKey("supersedes"))throw new ArgumentException("Use supersedes with send");
        if(command=="send"&&(to=="all"||to.Contains(",")||to.Contains(":"))){
            var copies=Fanout(actor,p,to,subject,Arg(p,"body"),thread,expires,authority);
            if(p.ContainsKey("supersedes"))Supersede(actor,p,Need(p,"supersedes"),thread);
            return copies;
        }
        if(command=="reply"){
            string prior=db.Run("SELECT data FROM mail WHERE id=? AND recipient=?",Need(p,"id"),actor).FirstOrDefault();
            if(prior==null)throw new ArgumentException("Unknown parent");
            var parent=Json.Read<Message>(prior);
            to=parent.From;subject=parent.Subject;thread=parent.Thread;
        }
        if(Restricted(to)&&(!Operator(actor,p)||command!="send"||p.ContainsKey("request-id")))throw new ArgumentException("Restricted. Only the authorized Claude coordinator or the local operator may message this agent. Codex cannot contact it.");
        var sent=Deliver(key,actor,to,subject,Arg(p,"body"),thread,null,expires,authority);
        if(command=="send"&&p.ContainsKey("supersedes"))Supersede(actor,p,Need(p,"supersedes"),thread);
        return sent;
    }
    Message Deliver(string id,string from,string to,string subject,string body,string thread,string target,long? expires,string authority){
        if(target!=null&&Restricted(to))throw new ArgumentException("Restricted agents receive only direct coordinator or operator mail");
        if(String.IsNullOrWhiteSpace(body)||body.Length>12000||String.IsNullOrWhiteSpace(subject))throw new ArgumentException("Supply a subject and body up to 12000 characters");
        var m=new Message{Id=id,At=now,From=from,To=Valid(to),Subject=subject,Body=body,Thread=thread,Target=target,Expires=expires,Authority=authority};
        db.Run("INSERT INTO mail(id,recipient,data) VALUES(?,?,?)",m.Id,to,Json.Of(m));
        if(!Restricted(to))Event("mail.sent",from,new {m.Id,m.To,m.Thread,m.Target,m.Authority,m.Expires});return m;
    }
    // One copy to each recipient of a comma-separated target list: agent names, role:<name>, provider:<prefix> or all.
    // all and provider: need the coordinator, or a lead for its own provider. Role addressing is open to every agent.
    // Copies share one thread and record the target, so replies go to the sender. An unknown role or no recipient is refused.
    object Fanout(string actor,Dictionary<string,string> p,string to,string subject,string body,string thread,long? expires,string authority){
        var names=new List<string>();var held=Holders();
        var parts=to.Split(',').Select(x=>x.Trim()).ToArray();
        // The stored and exported target is the normalised list, checked part by part.
        to=String.Join(",",parts);
        foreach(string part in parts){
            string[] list;
            if(part=="all"||part.StartsWith("provider:")){
                string provider=part=="all"?null:part.Substring(9);
                if(provider!=null&&!Regex.IsMatch(provider,@"^(codex|claude)\z"))throw new ArgumentException("Use provider:codex or provider:claude");
                if(!Coordinator(actor,p)&&(provider==null||!Lead(actor,provider+"-")))throw new ArgumentException("Only the coordinator, or a lead for its own provider, may send to "+part);
                names.AddRange(s.Agents.Keys.Where(n=>s.Tokens.ContainsKey(n)&&(provider==null||n.StartsWith(provider+"-"))));
            }else if(part.StartsWith("role:")){
                if(!held.TryGetValue(RoleName(part.Substring(5)),out list))throw new ArgumentException("Unknown role "+part.Substring(5)+". Read roles for the current list.");
                names.AddRange(list);
            }else{
                if(Restricted(part))throw new ArgumentException("Restricted agents receive only direct coordinator or operator mail");
                names.Add(Valid(part));
            }
        }
        // One place keeps restricted agents out of every expanded address.
        var targets=names.Where(n=>n!=actor&&!Restricted(n)).Distinct().ToArray();
        if(targets.Length==0)throw new ArgumentException("No recipient for "+to+" other than the sender. Nothing was sent.");
        return new{Target=to,Thread=thread,Messages=targets.Select(n=>Deliver(Guid.NewGuid().ToString("N"),actor,n,subject,body,thread,to,expires,authority)).ToArray()};
    }
    object ReadData(string name){
        try{
            string data=File.ReadAllText(Path.Combine(root,name));
            if(name.EndsWith(".js"))data=data.Substring(data.IndexOf('=')+1).Trim().TrimEnd(';');
            return Json.Read<object>(data);
        }catch(Exception){return null;}
    }
    // Stopping the host needs the coordinator key and no outstanding tickets.
    public void Stop(Dictionary<string,string> p){
        if(Restricted(Arg(p,"as"))||!Key(CoordinatorFile,Arg(p,"coordinator")))throw new ArgumentException("Coordinator key required");
        if(s.Tickets.Count!=0)throw new ArgumentException("Release or cancel outstanding tickets first");
    }
    // Every parameter a command can take. Anything else is a typo and is refused.
    static readonly HashSet<string> Known=new HashSet<string>{"cmd","as","session","token","authorization","coordinator","now","touch","was","next","plan","checkpoint",
        "state","context","context-loaded","to","subject","body","request-id","id","resource","seconds","purpose","approval","ticket","worker","confirmed",
        "reason","for","after","agent","since","unread","all","expires","supersedes","action","role","agents","slots"};
    public string Handle(Dictionary<string,string> p,long time){
        foreach(string name in p.Keys)if(!Known.Contains(name))throw new ArgumentException("Unknown parameter --"+name);
        Tick(time);string cmd=Need(p,"cmd");
        string actor=Arg(p,"as");
        if(cmd=="observe"){
            Authenticate(cmd,actor,p);
            string who=Valid(Need(p,"for"));
            if(Restricted(actor)||!Restricted(who)||!Lead(actor,who)&&!Coordinator(actor,p))throw new ArgumentException("Only the coordinator or a lead may observe restricted agents.");
            var observed=Need(p,"state");
            if(observed!="active"&&observed!="offline")throw new ArgumentException("Use active or offline");
            db.Run("BEGIN IMMEDIATE");
            try{Presence(observed=="active"?"heartbeat":"leave",who);Commit();}catch{Rollback();throw;}
            Publish();return Json.Of(Roster());
        }
        if(Restricted(actor)){
            if(cmd=="register")cmd="join";
            db.Run("BEGIN IMMEDIATE");
            string presence;
            try{
                bool first=Authenticate(cmd,actor,p);
                presence=cmd=="inbox"||cmd=="messages"?Json.Of(Inbox(actor,p)):Json.Of(Presence(cmd,actor));
                if(first)presence=WithToken(presence,Issue(actor,p));
                Commit();
            }catch{Rollback();throw;}
            Publish();return presence;
        }
        if(Restricted(Arg(p,"to"))&&(!Operator(actor,p)||cmd!="send"||p.ContainsKey("request-id")))
            throw new ArgumentException("Restricted. Only the authorized Claude coordinator or the local operator may message this agent. Codex cannot contact it.");
        switch(cmd){
            case "ping":return Json.Of(new{version=1,pid=Process.GetCurrentProcess().Id});
            case "agents":case "status":return Json.Of(Board());
            case "locks":case "queue":return Json.Of(Locks());
            case "recovery":return Json.Of(RecoveryView());
            case "usage":return Json.Of(p.ContainsKey("agent")?History(p):new{claude=ReadData("claude.js"),codex=ReadData("codex.js")});
            case "candidates":return Json.Of(Candidates());
            case "usage/agents":return Json.Of(ReadData("activity.js"));
            case "skills":return Json.Of(ReadData("roster.json"));
            case "goals":return Json.Of(ReadData("goals.json"));
            case "roles":return Json.Of(RoleList());
            case "free":return Json.Of(Free());
            case "events":return Json.Of(Events(p));
        }
        if(cmd=="register")cmd="join";
        bool fresh=false;
        if(actor!=settings.OperatorName||!(cmd=="approve"||cmd=="revoke"||cmd=="supersede"||cmd=="send"&&Restricted(Arg(p,"to")))){
            Valid(actor);fresh=Authenticate(cmd,actor,p);
        }
        if(cmd=="messages"||cmd=="inbox")return Json.Of(Inbox(actor,p));
        string key=Arg(p,"request-id"),fingerprint=null;
        if((cmd=="approve"||cmd=="revoke")&&key!="")throw new ArgumentException("Overrides cannot use replay keys");
        if(key!=""){
            if(!Regex.IsMatch(key,@"^[a-zA-Z0-9._-]{1,80}$"))throw new ArgumentException("Invalid request ID");
            key=actor+"."+key;
            fingerprint=Json.Of(new SortedDictionary<string,string>(p.Where(k=>k.Key!="authorization"&&k.Key!="coordinator"&&k.Key!="token").ToDictionary(k=>k.Key,k=>k.Value)));
            var earlier=db.Run("SELECT input FROM replies WHERE id=?",key);
            if(earlier.Count!=0){
                if(earlier[0]!=fingerprint)throw new ArgumentException("Request ID already used");
                if(cmd=="request"||cmd=="renew"){
                    string old=Json.Read<Ticket>(db.Run("SELECT data FROM replies WHERE id=?",key)[0]).Id;
                    var current=s.Tickets.FirstOrDefault(x=>x.Id==old);
                    if(current==null)throw new ArgumentException("Ticket expired");
                    return Json.Of(current);
                }
                return db.Run("SELECT data FROM replies WHERE id=?",key)[0];
            }
        }
        string result,token=null;db.Run("BEGIN IMMEDIATE");
        try{
            if(fresh)token=Issue(actor,p);
            switch(cmd){
                case "report":result=Json.Of(Report(actor,p));break;
                case "set":case "join":case "done":case "leave":case "heartbeat":
                    Work(cmd,actor,p);result=Json.Of(s.Agents[actor]);break;
                case "approve":case "request":case "renew":case "release":case "cancel":case "revoke":
                    result=Json.Of(Queue(cmd,actor,p));break;
                case "send":case "reply":case "read":result=Json.Of(Post(cmd,actor,p));break;
                case "role":result=Json.Of(Role(actor,p));break;
                case "supersede":Supersede(actor,p,Need(p,"id"),null);result=Json.Of(new{superseded=Need(p,"id")});break;
                default:throw new ArgumentException("Unknown command");
            }
            if(key!="")db.Run("INSERT INTO replies(id,input,data) VALUES(?,?,?)",key,fingerprint,result);
            Commit();
        }catch{Rollback();throw;}
        Sweep();Grant();
        if(cmd=="heartbeat"||cmd=="set"||cmd=="join"||cmd=="done")Count(cmd,actor);
        if(cmd=="request"){
            var queued=s.Tickets.FirstOrDefault(x=>x.Id==Json.Read<Ticket>(result).Id);
            if(queued!=null)result=Json.Of(queued);
        }
        // The token is returned once and never stored with a replayable reply.
        if(token!=null)result=WithToken(result,token);
        if(cmd=="send"||cmd=="reply")Export();
        if(changed||cmd=="heartbeat"&&now-lastBoard>=10000)Publish();return result;
    }
    void Rollback(){try{db.Run("ROLLBACK");}finally{Load();}}
    public void Dispose(){
        if(db==null)return;
        db.Run("BEGIN IMMEDIATE");s.Orderly=true;Event("relay.stopped","relay",null);Commit();db.Dispose();db=null;
    }
 }
}
