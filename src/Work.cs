using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace AgentRelay {
 internal sealed class Agent {
    public string Name {get;set;}
    public string Was {get;set;}
    public string Now {get;set;}
    public string Next {get;set;}
    public string Touch {get;set;}
    public string Plan {get;set;}
    public string Checkpoint {get;set;}
    public string State {get;set;}
    public string Session {get;set;}
    public string ReportedBy {get;set;}
    public long Seen {get;set;}
    public bool Interrupted {get;set;}
    public long? ContextAt {get;set;}
    public double? Context {get;set;}
    // Skills and context loaded this session, as the agent reports them. Cleared with a new session.
    public string Loaded {get;set;}
    // When the agent marked itself free, or 0 while it is not free.
    public long FreeSince {get;set;}
    public bool Live(long t){return State!="offline"&&ReportedBy==null&&!Interrupted&&t>=Seen-1000&&t-Seen<90000;}
 }
 internal sealed class Ticket {
    public string Agent {get;set;}
    public string Id {get;set;}
    public string Resource {get;set;}
    public string Purpose {get;set;}
    public string Phase {get;set;}
    public int Seconds {get;set;}
    public long Expires {get;set;}
    public long Deadline {get;set;}
    public long Requested {get;set;}
    public int Worker {get;set;}
    // Process start time in UTC ticks. A PID alone can be reused by an unrelated process.
    public long WorkerStart {get;set;}
    public bool Warned {get;set;}
 }
 // Only the SHA-256 digest of a session token is kept, bound to the name and session it was issued for.
 internal sealed class Credential {
    public string Session {get;set;}
    public string Hash {get;set;}
 }
 internal sealed class State {
    public Dictionary<string,long> Presence {get;set;}
    public Dictionary<string,Credential> Tokens {get;set;}
    public Dictionary<string,Ticket> Approvals {get;set;}
    public long Started {get;set;}
    public long BootAt {get;set;}
    public bool Orderly {get;set;}
    public Dictionary<string,Agent> Agents {get;set;}
    public List<Ticket> Tickets {get;set;}
    public Dictionary<string,long> Gaps {get;set;}
    // Role assignments made by the coordinator. Each overrides the settings entry of the same name until cleared.
    public Dictionary<string,string[]> Roles {get;set;}
    public State(){
        Presence=new Dictionary<string,long>();Approvals=new Dictionary<string,Ticket>();Agents=new Dictionary<string,Agent>();Tickets=new List<Ticket>();Gaps=new Dictionary<string,long>();Tokens=new Dictionary<string,Credential>();Roles=new Dictionary<string,string[]>();
    }
 }
 internal sealed class Settings {
    public string OperatorName {get;set;}
    public string[] Restricted {get;set;}
    public int RefreshMinutes {get;set;}
    public string NodePath {get;set;}
    public string ProjectMail {get;set;}
    public string GpuLock {get;set;}
    public string[] GpuProviders {get;set;}
    public int MaxSeconds {get;set;}
    public int LongTurnSeconds {get;set;}
    public bool ExportProjectMail {get;set;}
    // Agent names the operator grants the lead role. A lead reports and observes agents of its own provider.
    public string[] Leads {get;set;}
    // Role names mapped to the agents holding them, for example docs, builds or review.
    public Dictionary<string,string[]> Roles {get;set;}
    public Settings(){OperatorName="operator";Restricted=new string[0];GpuProviders=new string[0];Leads=new string[0];Roles=new Dictionary<string,string[]>(); MaxSeconds=120; LongTurnSeconds=600;}
 }
 internal sealed class Message {
    public string Id {get;set;}
    public string From {get;set;}
    public string To {get;set;}
    public long At {get;set;}
    public string Thread {get;set;}
    public string Subject {get;set;}
    public string Body {get;set;}
    public long? ReadAt {get;set;}
    // The broadcast target a copy was sent to, such as role:docs, provider:codex or all, or null for mail to one agent.
    public string Target {get;set;}
    // After this time the message is expired and hidden from the default inbox.
    public long? Expires {get;set;}
    // When the sender or the coordinator superseded the message, and the thread of its replacement if there is one.
    public long? SupersededAt {get;set;}
    public string SupersededBy {get;set;}
    // Set by the relay: coordinator or operator when sent with that key, lead when the sender is a lead in settings.
    public string Authority {get;set;}
 }
 internal sealed partial class Relay {
    static string Valid(string s){
        if(!Regex.IsMatch(s,@"^(codex|claude)-[a-z][a-z0-9-]{0,38}\z"))throw new ArgumentException("Use a provider and name such as codex-example");
        return s;
    }
    static string One(string s){
        if(s.Length>500||s.Any(Char.IsControl))throw new ArgumentException("Use a single line up to 500 characters");
        return s=="-"?"":s.Trim();
    }
    static string Arg(Dictionary<string,string> p,string key,string fallback=""){
        string v; return p.TryGetValue(key,out v)?v:fallback;
    }
    static string Need(Dictionary<string,string> p,string key){
        string v=One(Arg(p,key));if(v.Length==0)throw new ArgumentException("Supply --"+key);return v;
    }
    bool Restricted(string name){return settings.Restricted.Contains(name,StringComparer.OrdinalIgnoreCase);}
    static bool Key(string file,string value){return value.Length>=32&&File.Exists(file)&&File.ReadAllText(file).Trim()==value;}
    // The operator proves itself with the operator key. The coordinator named in the roles file proves itself with the coordinator key.
    bool Operator(string actor,Dictionary<string,string> p){
        if(actor==settings.OperatorName)return Key(AdminFile,Arg(p,"authorization"));
        return actor.StartsWith("claude-")&&Coordinator(actor,p);
    }
    bool Coordinator(string actor,Dictionary<string,string> p){
        return actor==Arg(Roles(),"coordinator")&&Key(CoordinatorFile,Arg(p,"coordinator"));
    }
    // A lead holds no key. Its own session token proves it, and the role covers only agents of its provider.
    bool Lead(string actor,string who){
        return settings.Leads.Contains(actor)&&actor.Split('-')[0]==who.Split('-')[0];
    }
    static string Digest(string token){
        using(var hash=SHA256.Create())return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(token))).Replace("-","");
    }
    bool Present(string name){
        Agent a;long when;
        return Restricted(name)?s.Presence.TryGetValue(name,out when)&&when>0&&now-when<90000:s.Agents.TryGetValue(name,out a)&&a.Live(now);
    }
    // True when this call registers a session and needs a new token. A token implies its session; a supplied --session must match it.
    // Registering again under the same session issues a new token and invalidates the old one, so a restarted client is not locked out.
    // Another session cannot register a name held by a live session or by tickets.
    bool Authenticate(string cmd,string name,Dictionary<string,string> p){
        Credential c;string token=Arg(p,"token");
        bool known=s.Tokens.TryGetValue(name,out c);
        if(token!=""){
            if(!known||c.Hash!=Digest(token))throw new ArgumentException("Token does not match this agent");
            if(p.ContainsKey("session")&&p["session"]!=c.Session)throw new ArgumentException("--session differs from the session this token was issued for");
            p["session"]=c.Session;
            return false;
        }
        if(cmd!="join"&&cmd!="set")throw new ArgumentException("Supply this session's token with --token or RELAY_TOKEN. Register to obtain one.");
        if(!Regex.IsMatch(Arg(p,"session"),@"^[A-Za-z0-9_.-]{1,100}$"))throw new ArgumentException("Registration requires --session");
        if(known&&c.Session!=p["session"]&&(Present(name)||s.Tickets.Any(x=>x.Agent==name)))throw new ArgumentException("This name is held by a live session or by tickets. Register again from the same session, or wait until presence expires and its tickets end.");
        return true;
    }
    string Issue(string name,Dictionary<string,string> p){
        var bytes=new byte[32];
        using(var random=RandomNumberGenerator.Create())random.GetBytes(bytes);
        string token=Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
        s.Tokens[name]=new Credential{Session=Arg(p,"session"),Hash=Digest(token)};
        return token;
    }
    static string WithToken(string json,string token){
        var data=Json.Read<Dictionary<string,object>>(json);data["Token"]=token;return Json.Of(data);
    }
    object Presence(string cmd,string who){
        if(!new[]{"register","join","heartbeat","leave"}.Contains(cmd))throw new ArgumentException("Restricted. Only presence and receiving coordinator mail are available. Contact the local operator directly outside the project.");
        if(cmd!="leave")s.Presence[who]=now;
        else s.Presence[who]=-now;
        changed=true;return new{name=who,state=cmd=="leave"?"offline":"active",seen=now};
    }
    object Roster(){
        return settings.Restricted.Select(n=>{long when;bool known=s.Presence.TryGetValue(n,out when);return new{name=n,state=!known?"unknown":when<0?"offline":now-when<90000?"active":"stale",seen=known?(long?)Math.Abs(when):null};}).ToArray();
    }
    Agent Report(string reporter,Dictionary<string,string> p){
        string who=Valid(Need(p,"for"));
        if(Restricted(who))throw new ArgumentException("Restricted. No project assignment.");
        if(!Lead(reporter,who)&&!Coordinator(reporter,p))throw new ArgumentException("Use a lead of the agent's provider, or the coordinator with the coordinator key");
        Agent a;
        if(s.Agents.TryGetValue(who,out a)&&(a.ReportedBy==null||a.Interrupted))throw new ArgumentException("Preserving the agent's own handoff. Ask the owner to update it.");
        var item=new Agent{Name=who,ReportedBy=reporter,Was=One(Arg(p,"was")),Now=One(Arg(p,"now")),Next=One(Arg(p,"next")),
             Touch=One(Arg(p,"touch")),Plan=One(Arg(p,"plan")),Checkpoint=One(Arg(p,"checkpoint")),Session="",State="reported",Seen=now};
        s.Agents[who]=item;Event("work.reported",reporter,item);return item;
    }
    void Work(string cmd,string name,Dictionary<string,string> p){
        Agent a;
        if(!s.Agents.TryGetValue(name,out a)){
            if(cmd!="set"&&cmd!="join")throw new ArgumentException("Register with set or join first");
            a=new Agent{Name=name,State="idle",Now="",Next="",Was="",Plan="",Touch="",Checkpoint="",Session=""};
            s.Agents.Add(name,a);
        }
        if(a.ReportedBy!=null){
            if(cmd!="set"&&cmd!="join")throw new ArgumentException("Confirm lead report with set first");
            a.ReportedBy=null;
        }
        string session=One(Arg(p,"session",a.Session));
        if(session!=""&&!Regex.IsMatch(session,@"^[A-Za-z0-9_.-]{1,100}$"))throw new ArgumentException("Invalid session identifier");
        if(session!=""&&s.Agents.Values.Any(other=>other.Name!=name&&other.Session==session))throw new ArgumentException("Session already registered to another name");
        if(a.Session!=""&&a.Session!=session&&a.Live(now))throw new ArgumentException("This name is active in a different session");
        if(a.Session!=""&&!p.ContainsKey("session"))throw new ArgumentException("Supply the registered --session");
        if(cmd=="heartbeat"&&(a.Interrupted||a.State=="offline"))throw new ArgumentException("Inspect recovery and set current work before resuming");
        if(cmd=="join"&&a.Interrupted)throw new ArgumentException("Interrupted work is saved. Use set --now after review");
        if(cmd=="set"&&a.Interrupted&&!p.ContainsKey("now"))throw new ArgumentException("Confirm --now to resume an interrupted agent");
        // A new session starts without the old one's context, loaded skills or free state.
        if(session!=a.Session){a.Context=null;a.ContextAt=null;a.Loaded=null;a.FreeSince=0;if(a.State=="free")a.State="idle";}
        a.Session=session;
        if(cmd=="done"||cmd=="leave"){
            if(s.Tickets.Any(x=>x.Agent==name))throw new ArgumentException("Release or cancel outstanding tickets first");
            if(a.Now!="")a.Was=a.Now;
            a.Now="";a.Touch="";a.State=cmd=="leave"?"offline":a.State=="free"?"free":"idle";
        } else if(cmd!="heartbeat") {
            // Going free ends the current task and keeps its checkpoint. A free agent stays free until set --now gives it work.
            bool free=Arg(p,"state")=="free";
            if(free&&s.Tickets.Any(x=>x.Agent==name))throw new ArgumentException("Release or cancel outstanding tickets first");
            string task=One(Arg(p,"now",free?"":a.Now));
            if(task!=a.Now){
                if(a.Now!="")a.Was=a.Now;
                a.Touch="";
                if(!free)a.Checkpoint="";
                if(task!=""&&task==a.Next){a.Touch=a.Plan;a.Next="";a.Plan="";}
            }
            a.Now=task;
            a.State=One(Arg(p,"state",task!=""?"working":a.State=="free"?"free":"idle"));
            if(!new[]{"working","waiting-lock","waiting-answer","idle","free"}.Contains(a.State))throw new ArgumentException("State must be working, waiting-lock, waiting-answer, idle or free");
            if((a.State=="idle"||a.State=="free")!=(task==""))throw new ArgumentException("Active work needs --now, and idle or free needs none. Use done to finish work.");
            a.Touch=One(Arg(p,"touch",a.Touch));
            a.Was=One(Arg(p,"was",a.Was));
        }
        if(cmd!="heartbeat"){
            string next=One(Arg(p,"next",a.Next));
            if(next!=a.Next)a.Plan="";
            a.Next=next;a.Plan=One(Arg(p,"plan",a.Plan));
            if((a.Plan!=""&&a.Next=="")||(a.Touch!=""&&a.Now==""))throw new ArgumentException("Attach scopes to a current or planned task");
            a.Checkpoint=One(Arg(p,"checkpoint",a.Checkpoint));
            a.Loaded=One(Arg(p,"context-loaded",a.Loaded??""));
        }
        if(a.State!="free")a.FreeSince=0;else if(a.FreeSince==0)a.FreeSince=now;
        if(p.ContainsKey("context")){
            double v;
            if(!Double.TryParse(p["context"],System.Globalization.NumberStyles.AllowDecimalPoint,System.Globalization.CultureInfo.InvariantCulture,out v)||Double.IsNaN(v)||v<0||v>100)throw new ArgumentException("Context percent must be 0 to 100");
            a.Context=v;a.ContextAt=now;
        }
        a.Seen=now;a.Interrupted=false;
        if(cmd!="heartbeat")Event("work."+a.State,name,new {a.Now,a.Next,a.Was,a.Touch,a.Plan,a.Checkpoint,a.Loaded});
    }
    static IEnumerable<string> Scopes(string list){
        return (list??"").Split(';').Select(x=>x.Trim().Replace('\\','/').TrimEnd('/').ToLowerInvariant()).Where(x=>x.Length>0).Distinct();
    }
    internal static List<object> Conflicts(IEnumerable<Agent> agents,long t){
        var items=agents.Where(a=>a.State!="offline").OrderBy(a=>a.Name).ToArray();var result=new List<object>();
        for(int i=0;i<items.Length;i++)for(int j=i+1;j<items.Length;j++){
            var a=items[i];var b=items[j];
            foreach(var left in new[]{"now","next"})foreach(var right in new[]{"now","next"}){
                foreach(string u in Scopes(left=="now"?a.Touch:a.Plan))foreach(string v in Scopes(right=="now"?b.Touch:b.Plan)){
                    if(u==v||u.StartsWith(v+"/",StringComparison.Ordinal)||v.StartsWith(u+"/",StringComparison.Ordinal))
                        result.Add(new {first=a.Name,second=b.Name,left,right,scope=u.Length>v.Length?u:v,
                           kind=!a.Live(t)||!b.Live(t)?"check stale":left=="now"&&right=="now"?"active":"planned"});
                }
            }
        }
        return result;
    }
    // The coordinator comes from the roles file. Leads come only from settings.
    Dictionary<string,string> Roles(){
        var roles=new Dictionary<string,string>();
        try{
            foreach(var line in File.ReadLines(Path.Combine(settings.ProjectMail,"COORDINATOR.md")).Take(12)){
                var m=Regex.Match(line,@"^Coordinator:\s*\**(Codex|Claude)\s+([A-Za-z0-9-]+)",RegexOptions.IgnoreCase);
                if(m.Success)roles["coordinator"]=(m.Groups[1].Value+"-"+m.Groups[2].Value).ToLowerInvariant();
            }
        }catch(IOException){}catch(UnauthorizedAccessException){}
        foreach(var group in settings.Leads.GroupBy(n=>n.Split('-')[0]))roles[group.Key+" lead"]=String.Join(", ",group);
        return roles;
    }
    // Reserved roles cannot be assigned: the coordinator and leads come from the roles file and settings, and free lists agents marked free.
    static readonly string[] Keyed={"coordinator","lead","free"};
    static string RoleName(string s){
        if(!Regex.IsMatch(s,@"^[a-z0-9-]{1,40}\z"))throw new ArgumentException("Role names use a-z, 0-9 and dashes, up to 40 characters");
        return s;
    }
    // Every role with its holders: settings, then the coordinator's assignments, then the keyed roles.
    SortedDictionary<string,string[]> Holders(){
        var map=new SortedDictionary<string,string[]>(StringComparer.Ordinal);
        foreach(var pair in settings.Roles)map[pair.Key]=pair.Value;
        foreach(var pair in s.Roles)map[pair.Key]=pair.Value;
        string coordinator=Arg(Roles(),"coordinator");
        if(coordinator!="")map["coordinator"]=new[]{coordinator};
        if(settings.Leads.Length>0)map["lead"]=settings.Leads;
        map["free"]=s.Agents.Values.Where(a=>Standing(a.Name)=="free").Select(a=>a.Name).ToArray();
        // Restricted agents hold no role, whatever the roles file or settings say.
        foreach(var role in map.Keys.ToArray())map[role]=map[role].Where(n=>!Restricted(n)).ToArray();
        return map;
    }
    // Live agents marked free, longest free first, with what they last did and the context they have loaded.
    object Free(){
        var held=Holders();
        return s.Agents.Values.Where(a=>Standing(a.Name)=="free").OrderBy(a=>a.FreeSince).Select(a=>new{name=a.Name,provider=a.Name.Split('-')[0],since=a.FreeSince,freeFor=now-a.FreeSince,
            was=a.Was,checkpoint=a.Checkpoint,loaded=a.Loaded,next=a.Next,context=a.Context,seen=a.Seen,
            roles=held.Where(pair=>pair.Key!="free"&&pair.Value.Contains(a.Name)).Select(pair=>pair.Key).ToArray()}).ToArray();
    }
    string Standing(string name){
        Agent a;
        if(!s.Agents.TryGetValue(name,out a))return "unknown";
        return a.Interrupted?"interrupted":a.ReportedBy!=null?"reported":a.Live(now)?a.State:"offline";
    }
    object RoleList(){
        return Holders().Select(pair=>new{role=pair.Key,source=Keyed.Contains(pair.Key)?"keyed":s.Roles.ContainsKey(pair.Key)?"coordinator":"settings",
            holders=pair.Value.Select(n=>{Agent a;return new{name=n,state=Standing(n),seen=s.Agents.TryGetValue(n,out a)?(long?)a.Seen:null};}).ToArray()}).ToArray();
    }
    // Only the coordinator assigns roles. Set replaces the holders; clear returns the role to its settings entry, if any.
    object Role(string actor,Dictionary<string,string> p){
        if(!Coordinator(actor,p))throw new ArgumentException("Only the coordinator, with its token and the coordinator key, may change roles");
        string role=RoleName(Need(p,"role")),action=Need(p,"action");
        if(Keyed.Contains(role))throw new ArgumentException("The coordinator, lead and free roles are reserved");
        if(action=="set"){
            var names=Need(p,"agents").Split(',').Select(n=>Valid(n.Trim())).Distinct().ToArray();
            if(names.Any(Restricted))throw new ArgumentException("Restricted agents cannot hold roles");
            s.Roles[role]=names;
        }else if(action=="clear"){
            if(!s.Roles.Remove(role))throw new ArgumentException("The coordinator has not assigned this role");
        }else throw new ArgumentException("Use role set <role> <agents> or role clear <role>");
        string[] held;
        Event("role.changed",actor,new{role,action,holders=Holders().TryGetValue(role,out held)?held:new string[0]});
        return RoleList();
    }
    object Board(){
        var held=Holders();
        return new {at=now,started=s.Started,restart=restart,roles=Roles(),roleHolders=RoleList(),free=Free(),restricted=Roster(),
          agents=s.Agents.Values.OrderBy(a=>a.Name).Select(a=>new {a.Name,a.Was,a.Now,a.Next,a.Touch,a.Plan,a.Checkpoint,a.ReportedBy,a.Seen,a.Interrupted,a.Context,a.ContextAt,a.Loaded,a.FreeSince,
             Roles=held.Where(pair=>pair.Value.Contains(a.Name)).Select(pair=>pair.Key).ToArray(),state=Standing(a.Name)}).ToArray(),
          conflicts=Conflicts(s.Agents.Values,now),locks=Locks(),cursor=Cursor()};
    }
 }
}
