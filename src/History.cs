using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRelay {
 // One agent's activity over one sampling interval.
 internal sealed class Sample {
    public long At {get;set;}
    public string Agent {get;set;}
    public string State {get;set;}
    // The agent's reported context percent, only while it is live and the reading is at most two intervals old.
    public double? Context {get;set;}
    public int Heartbeats {get;set;}
    public int Sets {get;set;}
    public int Dones {get;set;}
    public long Working {get;set;}
    public long Waiting {get;set;}
    public long Free {get;set;}
    public long Idle {get;set;}
    // Grants that lapsed while the agent's worker still held them.
    public int Blocked {get;set;}
    public long? Tokens {get;set;}
 }
 internal sealed partial class Relay {
    // Samples every 15 minutes, kept for 7 days.
    const long Interval=900000,Keep=7L*86400000,Day=86400000;
    // Retirement candidates: context at or above 80% for an hour, free for two hours, or three blocked grants in a day.
    const double HighContext=80;
    const long HighContextFor=3600000,FreeFor=7200000;
    const int Trouble=3;
    long lastSample,lastAccount;
    // Counts and state time since the last sample. Kept in memory, so a restart starts a new interval.
    readonly Dictionary<string,Sample> tally=new Dictionary<string,Sample>();
    // The last day of samples, summarised when a sample is written so a publish reads none.
    sealed class Summary {
        public long Longest;
        public int Blocked;
        public object Series;
    }
    Dictionary<string,Summary> summaries;
    // The series as JSON, serialised once per sample, and the placeholder Publish replaces with it. The placeholder is random
    // per process, so no agent text can match it.
    string seriesJson="{}";
    static readonly string SeriesToken="series-"+Guid.NewGuid().ToString("N");
    // Reads of the usage table, for the check that a publish reads none.
    internal int usageReads;
    Sample Tally(string name){
        Sample t;
        if(!tally.TryGetValue(name,out t))tally[name]=t=new Sample{Agent=name};
        return t;
    }
    void Count(string cmd,string name){
        var t=Tally(name);
        if(cmd=="heartbeat")t.Heartbeats++;else if(cmd=="done")t.Dones++;else t.Sets++;
    }
    static bool LiveState(string state){return state=="working"||state=="idle"||state=="free"||state.StartsWith("waiting");}
    // Adds the time since the last tick to each agent's current state.
    void Account(){
        if(lastAccount!=0)foreach(var a in s.Agents.Values){
            string state=Standing(a.Name);var t=Tally(a.Name);long span=now-lastAccount;
            if(state=="working")t.Working+=span;else if(state.StartsWith("waiting"))t.Waiting+=span;else if(state=="free")t.Free+=span;else if(state=="idle")t.Idle+=span;
        }
        lastAccount=now;
    }
    // Token totals for the last 15 minutes from the usage collector, by agent, when its reading is fresh.
    // A malformed or partial file gives whatever could be read; rows with the same name add up.
    Dictionary<string,long> ProviderTokens(){
        var map=new Dictionary<string,long>();
        try{
            var data=ReadData("activity.js") as Dictionary<string,object>;
            object rows,at;
            if(data==null||!data.TryGetValue("rows",out rows)||!data.TryGetValue("at",out at)||now-Convert.ToInt64(at)>Interval)return map;
            foreach(var pair in (Dictionary<string,object>)rows)
                foreach(var row in ((System.Collections.IEnumerable)pair.Value).OfType<Dictionary<string,object>>()){
                    object bins,name,total;long had;
                    if(!row.TryGetValue("bins",out bins)||!row.TryGetValue("name",out name)||!(name is string))continue;
                    var first=((System.Collections.IEnumerable)bins).OfType<Dictionary<string,object>>().FirstOrDefault();
                    if(first==null||!first.TryGetValue("total",out total))continue;
                    string key=pair.Key+"-"+((string)name).ToLowerInvariant();
                    map[key]=(map.TryGetValue(key,out had)?had:0)+Convert.ToInt64(total);
                }
        }catch(Exception){}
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
                t.Context=LiveState(t.State)&&a.ContextAt.HasValue&&now-a.ContextAt.Value<=2*Interval?a.Context:null;
                t.Tokens=tokens.TryGetValue(a.Name,out used)?(long?)used:null;
                db.Run("INSERT INTO usage(at,agent,data) VALUES(CAST(? AS INTEGER),?,?)",now.ToString(),a.Name,Json.Of(t));
            }
            db.Run("DELETE FROM usage WHERE at<CAST(? AS INTEGER)",(now-Keep).ToString());
            db.Run("COMMIT");
        }catch{Rollback();throw;}
        tally.Clear();lastSample=now;
        Summarise();changed=true;
    }
    List<Sample> Samples(string agent,long since){
        usageReads++;
        return db.Run("SELECT data FROM usage WHERE agent=? AND at>=CAST(? AS INTEGER) ORDER BY at",agent,since.ToString()).Select(x=>Json.Read<Sample>(x)).ToList();
    }
    // Rebuilds the day summaries in one read. The high-context run counts consecutive samples with a reading at or above
    // the threshold; a missing reading or a gap of more than two intervals ends it.
    void Summarise(){
        usageReads++;
        summaries=new Dictionary<string,Summary>();
        var rows=db.Run("SELECT data FROM usage WHERE at>=CAST(? AS INTEGER) ORDER BY at",(now-Day).ToString()).Select(x=>Json.Read<Sample>(x));
        foreach(var group in rows.GroupBy(x=>x.Agent)){
            var list=group.ToList();var sum=new Summary();long run=0,previous=0;
            foreach(var x in list){
                run=x.Context>=HighContext&&(run==0||x.At-previous<=2*Interval)?run+Interval:x.Context>=HighContext?Interval:0;
                previous=x.At;sum.Longest=Math.Max(sum.Longest,run);sum.Blocked+=x.Blocked;
            }
            sum.Series=list.Select(x=>new{x.At,x.Context,x.Working,x.Tokens}).ToArray();
            summaries[group.Key]=sum;
        }
        seriesJson=Json.Of(summaries.OrderBy(pair=>pair.Key,StringComparer.Ordinal).ToDictionary(pair=>pair.Key,pair=>pair.Value.Series));
    }
    Summary SummaryOf(string agent){
        if(summaries==null)Summarise();
        Summary sum;
        return summaries.TryGetValue(agent,out sum)?sum:new Summary{Series=new object[0]};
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
            throw new ArgumentException("--since takes more than 0 and up to 168 hours");
        Sample current;
        tally.TryGetValue(agent,out current);
        return new{agent,since=hours,samples=Samples(agent,now-(long)(hours*3600000)),current,goals=Goals(agent)};
    }
    // Agents the coordinator or operator may want to retire, each with its reasons. Nothing is retired automatically.
    // Agents that are not live are never candidates for context or free time. Host restarts are not counted against anyone.
    object Candidates(){
        var list=new List<object>();
        foreach(var a in s.Agents.Values.OrderBy(x=>x.Name)){
            var reasons=new List<string>();var sum=SummaryOf(a.Name);string state=Standing(a.Name);
            if(LiveState(state)&&sum.Longest>=HighContextFor)reasons.Add("context at or above "+HighContext+"% for "+Hours(sum.Longest)+" h");
            if(state=="free"&&now-a.FreeSince>=FreeFor)reasons.Add("free for "+Hours(now-a.FreeSince)+" h with no work given");
            Sample t;tally.TryGetValue(a.Name,out t);
            int blocked=sum.Blocked+(t==null?0:t.Blocked);
            if(blocked>=Trouble)reasons.Add("blocked "+blocked+" times in 24 h");
            if(reasons.Count>0)list.Add(new{name=a.Name,reasons});
        }
        return list;
    }
    static string Hours(long ms){return (ms/3600000.0).ToString("0.#",System.Globalization.CultureInfo.InvariantCulture);}
    // The last day of samples per agent for the board's sparklines, as JSON.
    string Series(){
        if(summaries==null)Summarise();
        return seriesJson;
    }
 }
}
