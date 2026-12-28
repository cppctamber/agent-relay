using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRelay {
 // One agent's activity over one sampling interval.
 internal sealed class Sample {
    public long At {get;set;}
    public string Agent {get;set;}
    public string State {get;set;}
    public double? Context {get;set;}
    public int Heartbeats {get;set;}
    public int Sets {get;set;}
    public int Dones {get;set;}
    public long Working {get;set;}
    public long Waiting {get;set;}
    public long Free {get;set;}
    public long Idle {get;set;}
    public int Interruptions {get;set;}
    public int Blocked {get;set;}
    public long? Tokens {get;set;}
 }
 internal sealed partial class Relay {
    // Samples every 15 minutes, kept for 7 days.
    const long Interval=900000,Keep=7L*86400000;
    // Retirement candidates: context at or above 80% for an hour, free for two hours, or three interruptions and blocks in a day.
    const double HighContext=80;
    const long HighContextFor=3600000,FreeFor=7200000;
    const int Trouble=3;
    long lastSample,lastAccount;
    // Counts and state time since the last sample. Kept in memory, so a restart starts a new interval.
    readonly Dictionary<string,Sample> tally=new Dictionary<string,Sample>();
    Sample Tally(string name){
        Sample t;
        if(!tally.TryGetValue(name,out t))tally[name]=t=new Sample{Agent=name};
        return t;
    }
    void Count(string cmd,string name){
        var t=Tally(name);
        if(cmd=="heartbeat")t.Heartbeats++;else if(cmd=="done")t.Dones++;else t.Sets++;
    }
    // Adds the time since the last tick to each agent's current state.
    void Account(){
        if(lastAccount!=0)foreach(var a in s.Agents.Values){
            string state=Standing(a.Name);var t=Tally(a.Name);long span=now-lastAccount;
            if(state=="working")t.Working+=span;else if(state.StartsWith("waiting"))t.Waiting+=span;else if(state=="free")t.Free+=span;else if(state=="idle")t.Idle+=span;
        }
        lastAccount=now;
    }
    // Token totals for the last 15 minutes from the usage collector, by agent, when its reading is fresh.
    Dictionary<string,long> ProviderTokens(){
        var map=new Dictionary<string,long>();
        var data=ReadData("activity.js") as Dictionary<string,object>;
        object rows,at;
        if(data==null||!data.TryGetValue("rows",out rows)||!data.TryGetValue("at",out at)||now-Convert.ToInt64(at)>Interval)return map;
        foreach(var pair in (Dictionary<string,object>)rows)
            foreach(Dictionary<string,object> row in (System.Collections.IEnumerable)pair.Value){
                var first=((System.Collections.IEnumerable)row["bins"]).Cast<Dictionary<string,object>>().First();
                map[pair.Key+"-"+((string)row["name"]).ToLowerInvariant()]=Convert.ToInt64(first["total"]);
            }
        return map;
    }
    void SampleUsage(){
        if(lastSample==0)lastSample=now;
        if(now-lastSample<Interval)return;
        var tokens=ProviderTokens();
        db.Run("BEGIN IMMEDIATE");
        try{
            foreach(var a in s.Agents.Values){
                var t=Tally(a.Name);long used;
                t.At=now;t.State=Standing(a.Name);
                t.Context=a.ContextAt.HasValue&&a.ContextAt.Value>lastSample?a.Context:null;
                t.Tokens=tokens.TryGetValue(a.Name,out used)?(long?)used:null;
                db.Run("INSERT INTO usage(at,agent,data) VALUES(CAST(? AS INTEGER),?,?)",now.ToString(),a.Name,Json.Of(t));
            }
            db.Run("DELETE FROM usage WHERE at<CAST(? AS INTEGER)",(now-Keep).ToString());
            db.Run("COMMIT");
        }catch{Rollback();throw;}
        tally.Clear();lastSample=now;
    }
    List<Sample> Samples(string agent,long since){
        return db.Run("SELECT data FROM usage WHERE agent=? AND at>=CAST(? AS INTEGER) ORDER BY at",agent,since.ToString()).Select(x=>Json.Read<Sample>(x)).ToList();
    }
    object Goals(string agent){
        var goals=ReadData("goals.json") as System.Collections.IEnumerable;
        if(goals==null)return new object[0];
        return goals.OfType<Dictionary<string,object>>().Where(g=>{object owners;return g.TryGetValue("owners",out owners)&&owners is System.Collections.IEnumerable&&((System.Collections.IEnumerable)owners).OfType<string>().Contains(agent);})
            .Select(g=>{object title,state;g.TryGetValue("title",out title);g.TryGetValue("state",out state);return new{title,state};}).ToArray();
    }
    // usage --agent NAME --since HOURS: samples over the window, the unsampled current interval and the goals the agent owns.
    object History(Dictionary<string,string> p){
        string agent=Valid(Need(p,"agent"));double hours=24;
        if(p.ContainsKey("since")&&(!Double.TryParse(p["since"],System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out hours)||!(hours>0&&hours<=168)))
            throw new ArgumentException("--since takes 0 to 168 hours");
        Sample current;
        tally.TryGetValue(agent,out current);
        return new{agent,since=hours,samples=Samples(agent,now-(long)(hours*3600000)),current,goals=Goals(agent)};
    }
    // Agents the coordinator or operator may want to retire, each with its reasons. Nothing is retired automatically.
    object Candidates(){
        var list=new List<object>();
        foreach(var a in s.Agents.Values.OrderBy(x=>x.Name)){
            var reasons=new List<string>();
            var day=Samples(a.Name,now-86400000);
            long run=0,longest=0;double? last=null;
            foreach(var x in day){
                if(x.Context.HasValue)last=x.Context;
                run=last>=HighContext?run+Interval:0;longest=Math.Max(longest,run);
            }
            if(longest>=HighContextFor)reasons.Add("context at or above "+HighContext+"% for "+Hours(longest)+" h");
            if(Standing(a.Name)=="free"&&now-a.FreeSince>=FreeFor)reasons.Add("free for "+Hours(now-a.FreeSince)+" h with no work given");
            Sample t;tally.TryGetValue(a.Name,out t);
            int interrupted=day.Sum(x=>x.Interruptions)+(t==null?0:t.Interruptions),blocked=day.Sum(x=>x.Blocked)+(t==null?0:t.Blocked);
            if(interrupted+blocked>=Trouble)reasons.Add("interrupted "+interrupted+" and blocked "+blocked+" times in 24 h");
            if(reasons.Count>0)list.Add(new{name=a.Name,reasons});
        }
        return list;
    }
    static string Hours(long ms){return (ms/3600000.0).ToString("0.#",System.Globalization.CultureInfo.InvariantCulture);}
    // The last day of samples per agent for the board's sparklines.
    object Series(){
        return s.Agents.Keys.OrderBy(n=>n).ToDictionary(n=>n,n=>Samples(n,now-86400000).Select(x=>new{x.At,x.Context,x.Working,x.Tokens}).ToArray());
    }
 }
}
