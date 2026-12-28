using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AgentRelay {
 internal sealed partial class Relay {
    const int Lease=30000,Gap=2000;
    string Marker(Ticket x){return "AgentRelay "+x.Id+" "+x.Agent+" "+x.Purpose;}
    string Owner(){
        try{
            using(var f=new FileStream(settings.GpuLock,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var sr=new StreamReader(f)){
                var b=new char[700];int n=sr.ReadBlock(b,0,b.Length);
                return n==0?"External reservation":new string(b,0,n).Trim();
            }
        }catch(FileNotFoundException){return "";}catch(DirectoryNotFoundException){return "GPU lock directory missing";}
        catch(IOException){return "External reservation (busy)";}catch(UnauthorizedAccessException){return "GPU lock unreadable";}
    }
    bool Acquire(Ticket x){
        if(x.Resource!="gpu")return true;
        try{
            using(var f=new FileStream(settings.GpuLock,FileMode.CreateNew,FileAccess.Write,FileShare.Read)){
                byte[] b=Encoding.UTF8.GetBytes(Marker(x));f.Write(b,0,b.Length);f.Flush(true);
            }
            return true;
        }catch(IOException){return false;}catch(UnauthorizedAccessException){return false;}
    }
    // Start time of a running process in UTC ticks, or 0 when it has gone or cannot be read.
    internal static long StartOf(int pid){
        if(pid<=0)return 0;
        try{using(var p=Process.GetProcessById(pid))return p.HasExited?0:p.StartTime.ToUniversalTime().Ticks;}
        catch(ArgumentException){return 0;}catch(InvalidOperationException){return 0;}catch(System.ComponentModel.Win32Exception){return 0;}
    }
    // The bound worker counts as running only while its PID still names the process started at the bound time.
    internal static bool WorkerAlive(Ticket x){return x.Worker>0&&StartOf(x.Worker)==x.WorkerStart;}
    bool Permitted(Ticket x){return !Restricted(x.Agent)&&(x.Resource!="gpu"||settings.GpuProviders.Contains(x.Agent.Split('-')[0]));}
    // Ends a ticket. The GPU marker is removed by Sweep once the removal is committed.
    void Finish(Ticket x,string reason){
        if(x.Phase!="waiting"){
            if(WorkerAlive(x))throw new ArgumentException("Worker is still running. Stop your own job before release.");
            if(x.Resource=="gpu"){
                string current=Owner();
                if(current!=""&&current!=Marker(x))throw new ArgumentException("GPU marker differs. External owner left untouched.");
            }
            s.Gaps[x.Resource]=now+Gap;
        }
        s.Tickets.Remove(x);Event("lock."+reason,x.Agent,new{x.Id,x.Resource,x.Purpose});
    }
    // An override ends a held ticket whatever its worker or marker state, and records both. A foreign marker stays.
    void Drop(Ticket x,string reason){
        string current=x.Resource=="gpu"?Owner():"";
        s.Gaps[x.Resource]=now+Gap;s.Tickets.Remove(x);
        Event("lock."+reason,x.Agent,new{x.Id,x.Resource,x.Purpose,x.Worker,workerAlive=WorkerAlive(x),marker=current==""?"absent":current==Marker(x)?"ours":"foreign"});
    }
    // Removes our marker once no held ticket matches it: after a release, or left by a crash or power cut. Runs after commits, at startup and on tick.
    void Sweep(){
        var m=Regex.Match(Owner(),"^AgentRelay ([0-9a-f]{32}) ");
        if(!m.Success||s.Tickets.Any(x=>x.Id==m.Groups[1].Value&&x.Phase!="waiting"))return;
        try{File.Delete(settings.GpuLock);}catch(IOException){return;}catch(UnauthorizedAccessException){return;}
        Event("lock.marker-removed","relay",m.Groups[1].Value);
    }
    void QueueTick(){
        foreach(var x in s.Tickets.ToArray()){
            if(x.Phase=="waiting"){
                if(now>=x.Expires||!Permitted(x))Finish(x,"expired");
                continue;
            }
            bool ours=x.Resource!="gpu"||Owner()==Marker(x);
            // A blocked grant ends once its bound worker has exited and nothing else took the marker.
            if(x.Phase=="blocked"){
                if(x.Worker>0&&!WorkerAlive(x)&&ours)Finish(x,"worker-exited");
                continue;
            }
            if(!ours){
                x.Phase="blocked";Tally(x.Agent).Blocked++;Event("lock.marker-changed",x.Agent,x.Id);continue;
            }
            if(now>=x.Expires||!Permitted(x)){
                // A lease is permission, not proof a GPU process has actually gone. Only a bound worker that has exited proves it.
                if(x.Worker>0&&!WorkerAlive(x))Finish(x,"worker-exited");
                else if(WorkerAlive(x)||x.Resource=="gpu"){x.Phase="blocked";Tally(x.Agent).Blocked++;Event("lock.verify-stop",x.Agent,x.Id);}
                else Finish(x,"expired");
            }else if(!x.Warned&&x.Deadline-now<=10000){
                x.Warned=true;Event("lock.warning",x.Agent,x.Id);
            }
        }
    }
    // Grants each queue head in its own transactions. A GPU grant commits the granting phase before the marker exists,
    // so a crash between the two leaves a ticket that startup cancels and a marker Sweep removes.
    void Grant(){
        foreach(var x in s.Tickets.GroupBy(y=>y.Resource).Select(g=>g.First()).ToArray()){
            long gap;
            if(x.Phase!="waiting"||(s.Gaps.TryGetValue(x.Resource,out gap)&&now<gap)||x.Resource=="gpu"&&Owner()!="")continue;
            db.Run("BEGIN IMMEDIATE");
            try{
                if(x.Resource=="gpu"){
                    x.Phase="granting";Commit();db.Run("BEGIN IMMEDIATE");
                    if(!Acquire(x)){x.Phase="waiting";Commit();continue;}
                }
                x.Phase="granted";x.Deadline=now+1000L*x.Seconds;x.Expires=Math.Min(now+Lease,x.Deadline);
                Event("lock.granted",x.Agent,new{x.Id,x.Resource,x.Deadline});Commit();
            }catch{Rollback();throw;}
        }
    }
    object Locks(){
        return new{gpuProviders=settings.GpuProviders,maxSeconds=settings.MaxSeconds,approvedMaxSeconds=settings.LongTurnSeconds,slots=1,owner=Owner(),
          tickets=s.Tickets.Select(x=>new{x.Resource,x.Agent,x.Id,x.Purpose,x.Phase,x.Seconds,x.Requested,x.Expires,x.Deadline,x.Worker,
            position=x.Phase=="waiting"?1+s.Tickets.TakeWhile(t=>t!=x).Count(t=>t.Resource==x.Resource&&t.Phase=="waiting"):0}).ToArray()};
    }
    object Queue(string command,string name,Dictionary<string,string> p){
        Agent a;
        if(command=="approve"||command=="revoke"){
            if(name!=settings.OperatorName&&name!=Arg(Roles(),"coordinator"))throw new ArgumentException("Coordinator or operator required");
            if(!File.Exists(AdminFile)||File.ReadAllText(AdminFile).Trim()!=Need(p,"authorization"))throw new ArgumentException("Local operator authorization required");
        }
        if(command=="approve"){
            int seconds;var target=Valid(Need(p,"for"));
            if(Restricted(target)||!settings.GpuProviders.Contains(target.Split('-')[0])||!Int32.TryParse(Need(p,"seconds"),out seconds)||seconds<=settings.MaxSeconds||seconds>settings.LongTurnSeconds)
                throw new ArgumentException("Long GPU turn outside policy");
            var grant=new Ticket{Agent=target,Id=Guid.NewGuid().ToString("N"),Resource="gpu",Purpose=Need(p,"purpose"),Phase="approval",Seconds=seconds,Requested=now,Expires=now+600000};
            foreach(var key in s.Approvals.Where(pair=>pair.Value.Expires<=now).Select(pair=>pair.Key).ToArray())s.Approvals.Remove(key);
            s.Approvals[grant.Id]=grant;Event("lock.approved",name,grant);return grant;
        }
        if(command=="request"){
            if(!s.Agents.TryGetValue(name,out a)||!a.Live(now)||a.State=="offline")throw new ArgumentException("Register or refresh this agent first");
            var resource=Need(p,"resource").ToLowerInvariant();
            if(!Regex.IsMatch(resource,"^[a-z][a-z0-9.-]{0,48}$"))throw new ArgumentException("Invalid resource name");
            if(Arg(p,"slots","1")!="1")throw new ArgumentException("One slot per resource");
            int duration;
            if(!Int32.TryParse(Arg(p,"seconds","60"),out duration)||duration<1||duration>settings.LongTurnSeconds)
                throw new ArgumentException("Specify 1 to "+settings.MaxSeconds+" seconds");
            var x=new Ticket{Agent=name,Id=Guid.NewGuid().ToString("N"),Resource=resource,Purpose=Need(p,"purpose"),Seconds=duration,Phase="waiting",Requested=now,Expires=now+Lease};
            if(!Permitted(x))throw new ArgumentException("GPU denied by local policy.");
            if(s.Tickets.Any(y=>y.Resource==resource&&y.Agent==name))throw new ArgumentException("Ticket already exists");
            if(duration>settings.MaxSeconds){
                Ticket approval;
                if(resource!="gpu"||!s.Approvals.TryGetValue(Arg(p,"approval"),out approval)||approval.Expires<=now||approval.Agent!=name||approval.Seconds!=duration||approval.Purpose!=x.Purpose)
                    throw new ArgumentException("Limit "+settings.MaxSeconds+" seconds. A longer GPU turn requires a matching one-use coordinator approval.");
                s.Approvals.Remove(approval.Id);
            }
            s.Tickets.Add(x);Event("lock.queued",name,new{x.Id,x.Resource,x.Purpose});return x;
        }
        string id=Need(p,"ticket");
        var t=s.Tickets.FirstOrDefault(y=>y.Id==id);
        if(t==null)throw new ArgumentException("Unknown or expired ticket");
        if(command=="revoke"){
            string reason=Need(p,"reason");
            Event("lock.revoked",name,new{reason,t.Id,t.Agent});
            if(t.Phase=="waiting")Finish(t,"cancelled");
            else if(Arg(p,"confirmed")=="stopped")Drop(t,"override");
            else t.Phase="blocked";
            return Locks();
        }
        if(t.Agent!=name)throw new ArgumentException("Ticket owner mismatch");
        if(command=="renew"){
            if(t.Phase=="blocked")throw new ArgumentException("Permission withdrawn. Stop your worker.");
            if(p.ContainsKey("worker")){
                int pid;long start=0;
                if(t.Phase!="granted"||!Int32.TryParse(p["worker"],out pid)||(start=StartOf(pid))==0||(t.Worker!=0&&(t.Worker!=pid||t.WorkerStart!=start)))
                    throw new ArgumentException("Expected the running job PID for this grant");
                t.Worker=pid;t.WorkerStart=start;
            }
            t.Expires=t.Phase=="waiting"?now+Lease:Math.Min(t.Deadline,now+Lease);
            if(s.Agents.TryGetValue(name,out a))a.Seen=now;
            return t;
        }
        if((command=="cancel")!=(t.Phase=="waiting"))throw new ArgumentException("Cancel queued tickets and release held tickets");
        if(t.Resource=="gpu"&&command=="release"&&Arg(p,"confirmed")!="stopped")throw new ArgumentException("Confirm stopped with --confirmed stopped");
        Finish(t,command=="cancel"?"cancelled":"released");return Locks();
    }
 }
}
