using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics.Eventing.Reader;

namespace AgentRelay {
 internal sealed class Mark {
    public long At {get;set;}
    public int Id {get;set;}
    public Mark(){}
    public Mark(long at,int id){At=at;Id=id;}
 }
 internal sealed class Boot {
    public long At {get;set;}
    public string Kind {get;set;}
    public List<int> Evidence {get;set;}
 }
 internal static class Recovery {
    public static List<Boot> Classify(List<Mark> events){
        var boots=events.Where(e=>e.Id==12).OrderByDescending(e=>e.At).Take(8).ToList();
        var history=new List<Boot>();
        for(int i=0;i<boots.Count;i++){
            long t=boots[i].At;
            long before=i+1<boots.Count?boots[i+1].At:t-1800000;
            long after=i==0?t+600000:boots[i-1].At;
            var ids=events.Where(e=>{
                if(e.Id==1074||e.Id==13||e.Id==6006)return e.At<t && e.At>before && e.At>=t-1800000;
                return e.Id!=12 && e.At>=t-3000 && e.At<after && e.At<=t+600000;
            }).OrderBy(e=>e.At).Select(e=>e.Id).Distinct().ToList();
            string kind=ids.Contains(1001)?"bugcheck":ids.Contains(41)||ids.Contains(6008)?"unexpected":
                ids.Contains(13)||ids.Contains(6006)?"orderly":ids.Contains(1074)?"shutdown-requested":"unknown";
            history.Add(new Boot{At=t,Kind=kind,Evidence=ids});
        }
        return history;
    }
    public static List<Boot> Scan(){
        const string query="*[System[(Provider[@Name='Microsoft-Windows-Kernel-General'] and (EventID=12 or EventID=13)) or (Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or (Provider[@Name='EventLog'] and (EventID=6008 or EventID=6006)) or (Provider[@Name='User32'] and EventID=1074) or (Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001)]]";
        var rows=new List<Mark>();
        try{
            var q=new EventLogQuery("System",PathType.LogName,query){ReverseDirection=true};
            using(var reader=new EventLogReader(q)){
                for(int i=0;i<160;i++)using(var e=reader.ReadEvent()){
                    if(e==null) break;
                    if(e.TimeCreated.HasValue)rows.Add(new Mark(new DateTimeOffset(e.TimeCreated.Value).ToUnixTimeMilliseconds(),e.Id));
                }
            }
        }catch(Exception){return new List<Boot>();}
        return Classify(rows);
    }
 }
}
